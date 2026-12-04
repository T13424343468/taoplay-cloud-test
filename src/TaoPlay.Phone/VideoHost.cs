using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Android.Content;
using Android.Graphics;
using Android.Views;
using TaoAura.Video;
using TaoPlay.Phone.Bll;
using TaoPlay.Phone.Dal;
using TaoPlay.Phone.Model;
using TaoPlay.Platform.Android;
using Uri = Android.Net.Uri;

namespace TaoPlay.Phone
{
    /// <summary>
    /// 画面载体: 自绘纹理视图 (设计书路线B, 取代 libVLC 载体)。
    /// TextureView 是普通视图层, 退后台不销毁, 回前台画面原样保留;
    /// SurfaceTexture 就绪后把 Surface 交给宿主, 尺寸变化同步重算画面比例。
    /// </summary>
    public sealed class PlaybackCarrier : TextureView, TextureView.ISurfaceTextureListener
    {
        private readonly VideoHost _host;

        public PlaybackCarrier(Context context, VideoHost host) : base(context)
        {
            _host = host;
            SurfaceTextureListener = this;
        }

        public void OnSurfaceTextureAvailable(SurfaceTexture surface, int width, int height)
        {
            _host.OnCarrierSurfaceAvailable(new Surface(surface), width, height);
        }

        public bool OnSurfaceTextureDestroyed(SurfaceTexture surface)
        {
            _host.OnCarrierSurfaceDestroyed();
            return true;   // 系统可回收 SurfaceTexture, 内核侧已先摘面
        }

        public void OnSurfaceTextureSizeChanged(SurfaceTexture surface, int width, int height)
        {
            _host.OnCarrierSurfaceSizeChanged(width, height);
        }

        public void OnSurfaceTextureUpdated(SurfaceTexture surface) { }
    }

    /// <summary>
    /// 播放宿主: 自建内核 (设计书路线B)。视频=MediaCodec 硬解直出渲染;
    /// 音频=MediaExtractor+MediaCodec+AudioTrack, 音轨时钟驱动节奏;
    /// seek=flush+重定位; 倍速=AudioTrack PlaybackParams (tempo 口径, 不变调);
    /// AI/画质引擎经 AuraVideoEngine 挂点接入, 引擎不可用一律直出, 播放永不被引擎挡住。
    /// 界面层只负责界面与交互, 全部播放逻辑在这里。
    /// </summary>
    public sealed class VideoHost : IDisposable
    {
        private PlaybackCarrier? _carrier;
        private Surface? _viewSurface;      // 载体纹理就绪后的输出面
        private int _viewW, _viewH;
        private KernelSession? _session;
        private readonly List<VideoItem> _playlist = new();
        private int _index = -1;
        private string? _currentPath;
        private bool _noHistoryOnce;        // 外部点播 (content:// 临时拷贝) 单次豁免: 不进最近播放、不留续播记录
        private string? _aspectMode;        // null=跟随片源 "16:9" "4:3"
        private string? _logPath;

        /// <summary>状态文字 (给界面显示)。</summary>
        public event Action<string>? StatusChanged;
        /// <summary>播放结束 (自动切下一曲)。</summary>
        public event Action? PlaybackEnded;
        /// <summary>进度变化 (当前位置毫秒, 总时长毫秒)。</summary>
        public event Action<long, long>? TimeUpdated;
        /// <summary>当前播放的视频变了 (新路径, 用于刷新界面标题)。</summary>
        public event Action<string?>? CurrentPathChanged;

        public string? CurrentPath => _currentPath;
        public bool IsPlaying => _session?.IsPlaying ?? false;
        /// <summary>循环播放当前视频 (结束后自动重播)。</summary>
        public bool LoopEnabled { get; set; }
        public long PositionMs => _session?.PositionUs / 1000 ?? 0;
        public long DurationMs => _session?.DurationUs / 1000 ?? 0;

        // ---------- 载体接线 ----------

        /// <summary>初始化播放内核 (在 Activity.OnCreate 调用一次): 只接载体, 内核会话随起播创建。</summary>
        public void Init(PlaybackCarrier carrier)
        {
            _carrier = carrier;
            try
            {
                var logsDir = new Java.IO.File(carrier.Context!.GetExternalFilesDir(null), "logs");
                logsDir.Mkdirs();
                _logPath = System.IO.Path.Combine(logsDir.AbsolutePath!, "play.log");
                if (System.IO.File.Exists(_logPath) && new FileInfo(_logPath).Length > 300000) System.IO.File.Delete(_logPath);
            }
            catch (Exception ex) { LogLine($"日志目录初始化失败: {ex.GetType().Name} {ex.Message}"); }
            LogLine($"=== 内核启动 {DateTime.Now:yyyy-MM-dd HH:mm:ss} ===");
        }

        /// <summary>主题重绘等场景复用内核, 只把画面出口换成新载体视图。</summary>
        public void AttachView(PlaybackCarrier carrier)
        {
            if (ReferenceEquals(_carrier, carrier)) return;
            _carrier = carrier;
            // 新载体纹理就绪后会经 OnCarrierSurfaceAvailable 走热态换面
        }

        /// <summary>播放页显示或回前台时把播放器重新接到当前画面出口 (热态换面, 不重建内核)。</summary>
        public void ReattachVideoView()
        {
            var s = _viewSurface;
            if (s != null) _session?.SetSurface(s);
        }

        internal void OnCarrierSurfaceAvailable(Surface surface, int width, int height)
        {
            _viewSurface = surface;
            _viewW = width;
            _viewH = height;
            var pending = _pendingStart;
            _pendingStart = null;
            if (pending is { } p)
            {
                // 挂起的起播: 面到了, 现在才真正开内核 (带面解码, 帧直出上屏)
                StartSessionCore(p.Path, p.ResumeMs);
            }
            else
            {
                _session?.SetSurface(surface);
            }
            ApplyAspect();
        }

        internal void OnCarrierSurfaceDestroyed()
        {
            // 面已销毁: 旧 Surface 引用作废, 不得再喂给下一个会话 (死面开解码器=黑屏)
            _viewSurface = null;
            _session?.SetSurface(null);
        }

        internal void OnCarrierSurfaceSizeChanged(int width, int height)
        {
            _viewW = width;
            _viewH = height;
            ApplyAspect();
        }

        // ---------- 播放控制 ----------

        /// <summary>设置播放列表并从 index 开始播。</summary>
        public void PlayList(IEnumerable<VideoItem> items, int index)
        {
            _playlist.Clear();
            _playlist.AddRange(items);
            _index = index;
            if (index >= 0 && index < _playlist.Count)
                PlayItem(_playlist[index]);
        }

        private void PlayItem(VideoItem item) => PlayPath(item.Path);

        private void PlayPath(string path)
        {
            bool externalOnce = _noHistoryOnce;
            _noHistoryOnce = false;
            if (!externalOnce) SaveResume();   // 记住上一部 (外部点播不留痕迹, 不记)

            _currentPath = path;
            CurrentPathChanged?.Invoke(path);

            double? resumeMs = null;
            if (!externalOnce && AppSettings.Current.Resume.TryGetValue(path, out var ms) && ms > 30000)
                resumeMs = ms;
            if (!externalOnce)
                PlaybackHistory.RecordRecent(AppSettings.Current, path, DateTimeOffset.Now);

            StartSession(path, resumeMs);
        }

        /// <summary>播放 content:// 等系统地址 (文件选择器返回的地址): 拷到缓存目录后播放。
        /// 缓存自愈: 临时拷贝只留最新一份, 旧拷贝当场清; 外部请求不留进最近播放。</summary>
        public void PlayContentUri(Uri uri)
        {
            var ctx = _carrier?.Context;
            if (ctx == null) return;
            try
            {
                var olds = ctx.CacheDir?.ListFiles();
                if (olds != null)
                    foreach (var f in olds)
                        if (f.Name.StartsWith("选中视频_", StringComparison.Ordinal)) f.Delete();
            }
            catch (Exception ex) { LogLine($"缓存清理失败: {ex.GetType().Name} {ex.Message}"); }
            var seg = uri.LastPathSegment ?? "video";
            var ext = System.IO.Path.GetExtension(seg);
            if (string.IsNullOrEmpty(ext)) ext = ".mp4";
            var tmp = new Java.IO.File(ctx.CacheDir!, "选中视频_" + DateTime.Now.Ticks + ext);
            using (var src = ctx.ContentResolver!.OpenInputStream(uri))
            {
                if (src == null) { NotifyStatus("读不到这个视频的内容"); return; }
                using var dst = new FileStream(tmp.AbsolutePath, FileMode.Create);
                src.CopyTo(dst);
            }
            _noHistoryOnce = true;
            PlayPath(tmp.AbsolutePath);
        }

        /// <summary>起播一个内核会话 (旧会话先收干净)。
        /// 面未就绪 (首次进播放页/退页重进) 时挂起, 等载体面到了再开内核——
        /// 空面开解码器会落进 CPU 帧 mode, 帧永远不上屏且无法热切, 是「打开视频不出画」的根因。</summary>
        private (string Path, double? ResumeMs)? _pendingStart;

        private void StartSession(string path, double? resumeMs)
        {
            _session?.StopAndDispose();
            _session = null;
            if (_carrier == null) return;
            if (_viewSurface == null)
            {
                _pendingStart = (path, resumeMs);
                return;
            }
            StartSessionCore(path, resumeMs);
        }

        private void StartSessionCore(string path, double? resumeMs)
        {
            if (_carrier == null || _viewSurface == null) return;
            var session = new KernelSession(this, path, _viewSurface);
            _session = session;
            session.Start(resumeMs);
            // 记住的倍速跟着每一次起播走 (切集/重播不丢)
            var saved = AppSettings.Current.PlaybackRate;
            if (saved > 0 && Math.Abs(saved - 1.0) > 0.01)
                session.SetSpeed((float)saved);
        }

        internal void NotifyStatus(string msg) => StatusChanged?.Invoke(msg);

        internal void NotifyTime(long posMs, long durMs) => TimeUpdated?.Invoke(posMs, durMs);

        internal void NotifyEnded()
        {
            if (LoopEnabled && _currentPath != null)
            {
                var path = _currentPath;
                Task.Run(() => PlayPath(path));
                return;
            }
            PlaybackEnded?.Invoke();
        }

        public void PlayNext()
        {
            if (_index + 1 < _playlist.Count)
            {
                _index++;
                PlayItem(_playlist[_index]);
            }
            else StatusChanged?.Invoke("已经是最后一个了");
        }

        public void PlayPrevious()
        {
            if (_index > 0)
            {
                _index--;
                PlayItem(_playlist[_index]);
            }
            else StatusChanged?.Invoke("已经是第一个了");
        }

        public void Pause() => _session?.Pause();
        public void Play() => _session?.Resume();

        /// <summary>把当前播放位置写进续播记录 (退出/切后台时调用)。</summary>
        public void SaveProgress() => SaveResume();

        public void Stop()
        {
            SaveResume();
            _pendingStart = null;
            _session?.StopAndDispose();
            _session = null;
        }

        public void SeekTo(long ms) => _session?.SeekTo(ms * 1000);

        public void SetRate(float rate) => _session?.SetSpeed(rate);

        /// <summary>画面比例: null=跟随片源, 否则 "16:9" / "4:3" 等。</summary>
        public void SetAspectRatio(string? aspect)
        {
            _aspectMode = aspect;
            ApplyAspect();
        }

        // ---------- 字幕 / 音轨 ----------

        /// <summary>字幕轨道数: 自建内核 v1 不做字幕渲染, 如实报 0 (界面提示"没有字幕轨道")。</summary>
        public int SpuTrackCount => 0;

        public int SpuTrack
        {
            get => -1;
            set => StatusChanged?.Invoke("当前内核暂不支持字幕轨道切换");
        }

        public int AudioTrackCount => _session?.AudioTrackCount ?? 0;

        /// <summary>切换音轨: 按轨索引重开音频站, 播放位置续上。</summary>
        public int AudioTrack
        {
            get => _session?.SelectedAudioTrack ?? -1;
            set
            {
                if (_session is null || value < 0) return;
                if (value == _session.SelectedAudioTrack) return;
                var pos = _session.PositionUs / 1000;
                _session.SwitchAudioTrack(value, pos);
            }
        }

        // ---------- 画面比例 ----------

        /// <summary>画面等比缩放 (2026-12-04 真机反馈: 画面尺寸不对): 纹理默认拉伸铺满载体,
        /// 这里按片源宽高比往回缩, 等比缩放后最大边铺满、另一边留黑边 (aspect-fit, 不变形不裁切)。
        /// 片源更宽→宽度铺满、上下黑边; 片源更高→高度铺满、左右黑边。
        /// 渲染线程也会调进来, 变换一律贴回主线程再落。</summary>
        internal void ApplyAspect()
        {
            var c = _carrier;
            if (c == null || _viewW <= 0 || _viewH <= 0) return;
            if (Android.OS.Looper.MyLooper() != Android.OS.Looper.MainLooper)
            {
                c.Post(ApplyAspectOnUi);
                return;
            }
            ApplyAspectOnUi();
        }

        private void ApplyAspectOnUi()
        {
            var c = _carrier;
            if (c == null || _viewW <= 0 || _viewH <= 0) return;
            double videoAspect = _session?.VideoAspect ?? 0;
            if (videoAspect <= 0) videoAspect = (double)_viewW / _viewH;
            double target = _aspectMode switch
            {
                "16:9" => 16.0 / 9,
                "4:3" => 4.0 / 3,
                _ => videoAspect,   // 跟随片源
            };
            try
            {
                var matrix = new Matrix();
                double viewAspect = (double)_viewW / _viewH;
                float sx = 1f, sy = 1f;
                if (target > viewAspect) sy = (float)(viewAspect / target);   // 片源更宽: 宽铺满, 高收回留黑边
                else if (target < viewAspect) sx = (float)(target / viewAspect); // 片源更高: 高铺满, 宽收回留黑边
                matrix.PostScale(sx, sy, _viewW / 2f, _viewH / 2f);
                c.SetTransform(matrix);
            }
            catch (Exception ex) { LogLine($"画面比例应用失败: {ex.GetType().Name} {ex.Message}"); }
        }

        // ---------- 续播记录 ----------

        private void SaveResume()
        {
            try
            {
                if (_session is null || _currentPath is null) return;
                var pos = _session.PositionUs / 1000;
                var len = _session.DurationUs / 1000;
                if (pos > 30000 && len > 0 && pos < len - 10000)
                    AppSettings.Current.Resume[_currentPath] = pos;
                else
                    AppSettings.Current.Resume.Remove(_currentPath);
                PlaybackHistory.TrimResume(AppSettings.Current);
                SettingsFile.Save(AppSettings.Current);
            }
            catch (Exception ex) { LogLine($"续播记录失败: {ex.GetType().Name} {ex.Message}"); }
        }

        private void LogLine(string msg)
        {
            try
            {
                if (_logPath == null) return;
                File.AppendAllText(_logPath, DateTime.Now.ToString("HH:mm:ss") + " " + msg + "\n");
            }
            catch (Exception) { /* 日志写不进不碍播放 */ }
        }

        internal void LogLineSafe(string msg) => LogLine(msg);

        public void Dispose()
        {
            SaveResume();
            _pendingStart = null;
            _session?.StopAndDispose();
            _session = null;
        }

        // ================= 内核会话 =================

        /// <summary>
        /// 一次播放会话: 解码站+音频站+引擎挂点, 后台线程按音轨时钟出帧。
        /// 线程模型: 控制字段经锁保护, 解码循环独占解码器; 换面/seek/倍速由循环在安全点执行。
        /// </summary>
        private sealed class KernelSession
        {
            private readonly VideoHost _host;
            private readonly string _path;
            private readonly CancellationTokenSource _cts = new();
            private readonly object _lock = new();
            private MediaCodecDecodeStation? _video;
            private AudioPlaybackStation? _audio;
            private IAuraVideoSink? _sink;
            private Thread? _loop;
            private Surface? _surface;          // 当前输出面 (视图面或引擎输入面)
            private bool _directRender = true;  // true=解码直出视图面; false=经引擎
            private volatile bool _paused;
            private volatile bool _stopped;
            private long _seekPendingUs = -1;
            private float _speed = 1f;
            private long _durationUs;
            private long _lastVideoPtsUs;
            private long _anchorRealNs;         // 无音轨时的系统时钟锚点
            private long _anchorPtsUs;
            private bool _anchorSet;
            private bool _endNotified;
            private int _videoW, _videoH;

            public KernelSession(VideoHost host, string path, Surface? viewSurface)
            {
                _host = host;
                _path = path;
                _surface = viewSurface;
            }

            public bool IsPlaying => !_paused && !_stopped;
            public long PositionUs => GetPositionUs();
            public long DurationUs => _durationUs;
            public int AudioTrackCount => _audio?.AudioTrackCount ?? 0;
            public int SelectedAudioTrack => _audio?.SelectedTrack ?? -1;

            /// <summary>片源宽高比 (解码器就绪后有效; 未知为 0)。竖拍片源带 90/270 旋转时宽高对调。</summary>
            public double VideoAspect
            {
                get
                {
                    if (_videoW <= 0 || _videoH <= 0) return 0;
                    int rot = _video?.Rotation ?? 0;
                    return (rot == 90 || rot == 270) ? (double)_videoH / _videoW : (double)_videoW / _videoH;
                }
            }

            private long GetPositionUs()
            {
                if (_audio is { } a && a.SelectedTrack >= 0) return a.CurrentPtsUs;
                // 无音轨: 按系统时钟推算
                lock (_lock)
                {
                    if (!_anchorSet) return _lastVideoPtsUs;
                    var elapsedUs = (KernelClock.NowNs - _anchorRealNs) / 1000;
                    return _anchorPtsUs + (long)(elapsedUs * _speed);
                }
            }

            public void Start(double? resumeMs)
            {
                _loop = new Thread(RunLoop) { IsBackground = true, Name = "TaoPlay-Video" };
                _loop.Start(resumeMs);
            }

            private void RunLoop(object? stateObj)
            {
                try
                {
                    OpenStations();
                    if (_video is null)
                    {
                        _host.NotifyStatus("播放失败: 这个文件打不开或编码不支持");
                        return;
                    }
                    if (stateObj is double resumeMs && resumeMs > 0)
                        Interlocked.Exchange(ref _seekPendingUs, (long)(resumeMs * 1000));

                    _host.NotifyStatus("");
                    long lastNotifyMs = -1;
                    while (!_cts.IsCancellationRequested)
                    {
                        if (_stopped) break;

                        // 安全点: 处理 seek (暂停态也要处理, 不借机改暂停状态)
                        long seekUs = Interlocked.Exchange(ref _seekPendingUs, -1);
                        if (seekUs >= 0)
                        {
                            _video.SeekTo(seekUs);
                            _audio?.SeekTo(seekUs);
                            lock (_lock) { _anchorSet = false; _lastVideoPtsUs = seekUs; }
                        }

                        if (_paused)
                        {
                            Thread.Sleep(30);
                            continue;
                        }

                        // 出帧: 直出模式按音轨时钟调度渲染时刻; 引擎模式帧交引擎
                        var frame = _video.PullFrame(10000, ScheduleRender);
                        if (frame is not null)
                        {
                            _lastVideoPtsUs = frame.PtsUs;
                            if (_video.Width > 0 && _video.Width != _videoW)
                            {
                                _videoW = _video.Width;
                                _videoH = _video.Height;
                                _host.ApplyAspect();   // 片源尺寸刚知道, 画面比例这才算得准, 立刻重贴
                            }
                            if (_audio is null)
                            {
                                lock (_lock)
                                {
                                    if (!_anchorSet)
                                    {
                                        _anchorRealNs = KernelClock.NowNs;
                                        _anchorPtsUs = frame.PtsUs;
                                        _anchorSet = true;
                                    }
                                }
                            }
                        }

                        // 进度上报 (节流 250ms)
                        var posMs = GetPositionUs() / 1000;
                        if (posMs / 250 != lastNotifyMs / 250)
                        {
                            lastNotifyMs = posMs;
                            _host.NotifyTime(posMs, _durationUs / 1000);
                        }

                        // 引擎挂点失活: 摘引擎回直出 (B15/R1 口径)
                        if (_sink is { IsFailed: true })
                        {
                            _host.LogLineSafe("引擎挂点失活, 摘引擎回直出");
                            try { _sink.Dispose(); } catch (Exception ex) { _host.LogLineSafe($"引擎挂点释放异常: {ex.GetType().Name} {ex.Message}"); }
                            _sink = null;
                            _directRender = true;
                            var s = _surface;
                            if (s != null) _video.SetOutputSurface(s);
                        }

                        // 结束判定: 视频出干 且 (无音轨 或 音频播完)
                        if (_video.OutputEnded && (_audio is null || _audio.Finished))
                        {
                            if (!_endNotified)
                            {
                                _endNotified = true;
                                _host.NotifyEnded();
                            }
                            break;
                        }
                    }
                }
                catch (Exception ex)
                {
                    if (!_stopped)
                    {
                        _host.LogLineSafe($"内核循环退出: {ex.GetType().Name} {ex.Message}");
                        _host.NotifyStatus("播放出了问题: " + ex.Message);
                    }
                }
            }

            /// <summary>渲染时刻调度: 直出模式按音轨时钟把帧 PTS 换算成系统时刻, 提前 20ms 交给解码器按时刻上屏。
            /// 已到点 (换算后落在过去) 的帧返回 0=立即上屏——个别机型对过去时间戳会丢帧, 不赌设备行为。</summary>
            private long ScheduleRender(long ptsUs)
            {
                var clockUs = GetPositionUs();
                var targetNs = KernelClock.NowNs + (long)((ptsUs - clockUs) * 1000 / Math.Max(_speed, 0.01f)) - 20_000_000;
                return targetNs > KernelClock.NowNs ? targetNs : 0;
            }

            /// <summary>开站: 引擎挂点可用走引擎, 否则直出。开站失败如实上报, 不静默。</summary>
            private void OpenStations()
            {
                var viewSurface = _surface;
                _audio = new AudioPlaybackStation();
                bool audioOk = _audio.TryOpen(_path);
                if (!audioOk) { _audio.Dispose(); _audio = null; }

                _video = new MediaCodecDecodeStation();
                Surface? decodeSurface = viewSurface;
                if (viewSurface != null)
                {
                    try
                    {
                        _sink = AuraVideoEngine.Current.CreateVideoSink(viewSurface);
                    }
                    catch (Exception ex)
                    {
                        _host.LogLineSafe($"引擎挂点创建失败降级直出: {ex.GetType().Name} {ex.Message}");
                        _sink = null;
                    }
                    if (_sink is not null)
                    {
                        decodeSurface = _sink.InputSurface;
                        _directRender = false;
                        _sink.SetOutputSurface(viewSurface);
                    }
                }
                if (!_video.TryOpen(_path, decodeSurface))
                {
                    _video.Dispose();
                    _video = null;
                    return;
                }
                _durationUs = Math.Max(_video.DurationUs, _audio?.DurationUs ?? 0);
                _host.LogLineSafe($"起播: {_path} 直出={_directRender} 音轨={(_audio is null ? "无" : _audio.SelectedTrack.ToString())}");
            }

            public void Pause()
            {
                _paused = true;
                _audio?.Pause();
            }

            public void Resume()
            {
                if (_stopped) return;
                _paused = false;
                _audio?.Resume();
            }

            public void SeekTo(long us)
            {
                if (_stopped) return;
                Interlocked.Exchange(ref _seekPendingUs, us);
                _audio?.SeekTo(us);
            }

            public void SetSpeed(float speed)
            {
                _speed = speed;
                lock (_lock)
                {
                    if (_anchorSet && _audio is null)
                    {
                        _anchorRealNs = KernelClock.NowNs;
                        _anchorPtsUs = _lastVideoPtsUs;
                    }
                }
                _audio?.SetSpeed(speed);
            }

            /// <summary>热态换面: 直出模式切解码器出口; 引擎模式切引擎输出。</summary>
            public void SetSurface(Surface? newSurface)
            {
                lock (_lock)
                {
                    _surface = newSurface;
                    if (newSurface is null)
                    {
                        // 摘面: 引擎挂点暂停输出 (保留最后帧), 解码器出口不动
                        try { _sink?.SetOutputSurface(null); } catch (Exception ex) { _host.LogLineSafe($"引擎摘面异常: {ex.GetType().Name} {ex.Message}"); }
                        return;
                    }
                    if (_directRender) _video?.SetOutputSurface(newSurface);
                    else
                    {
                        try { _sink?.SetOutputSurface(newSurface); }
                        catch (Exception ex)
                        {
                            _host.LogLineSafe($"引擎换面失败回直出: {ex.GetType().Name} {ex.Message}");
                            _sink = null;
                            _directRender = true;
                            _video?.SetOutputSurface(newSurface);
                        }
                    }
                }
            }

            /// <summary>音轨切换: 重开音频站, 播放位置续上 (视频解码器不动)。</summary>
            public void SwitchAudioTrack(int trackIndex, long posMs)
            {
                Task.Run(() =>
                {
                    try
                    {
                        _audio?.Dispose();
                        var fresh = new AudioPlaybackStation();
                        if (fresh.TryOpen(_path, trackIndex))
                        {
                            _audio = fresh;
                            fresh.SeekTo(posMs * 1000);
                            if (!_paused) fresh.Resume();
                            _host.NotifyStatus($"已切换到音轨 {trackIndex}");
                        }
                        else
                        {
                            fresh.Dispose();
                            _host.NotifyStatus("这条音轨切不过去");
                        }
                    }
                    catch (Exception ex)
                    {
                        _host.LogLineSafe($"音轨切换失败: {ex.GetType().Name} {ex.Message}");
                        _host.NotifyStatus("音轨切换没成功: " + ex.Message);
                    }
                });
            }

            public void StopAndDispose()
            {
                if (_stopped) return;
                _stopped = true;
                try { _cts.Cancel(); } catch (Exception ex) { _host.LogLineSafe($"会话取消异常: {ex.GetType().Name} {ex.Message}"); }
                try { if (!Thread.CurrentThread.Equals(_loop)) _loop?.Join(1000); }
                catch (Exception ex) { _host.LogLineSafe($"内核循环收尾异常: {ex.GetType().Name} {ex.Message}"); }
                _audio?.Dispose();
                _video?.Dispose();
                try { _sink?.Dispose(); } catch (Exception ex) { _host.LogLineSafe($"引擎挂点释放异常: {ex.GetType().Name} {ex.Message}"); }
                _audio = null;
                _video = null;
                _sink = null;
                _cts.Dispose();
            }
        }
    }

    /// <summary>单调系统时钟 (纳秒), 供无音轨时的播放节奏与渲染调度。</summary>
    internal static class KernelClock
    {
        public static long NowNs =>
            System.Diagnostics.Stopwatch.GetTimestamp() * 1_000_000_000L / System.Diagnostics.Stopwatch.Frequency;
    }
}

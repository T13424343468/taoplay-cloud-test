using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Android.Content;
using Android.Graphics;
using Android.Views;
using TaoPlay.Phone.Bll;
using TaoPlay.Phone.Dal;
using TaoPlay.Phone.Model;
using TaoPlay.Platform.Android;
using TaoAura.Video;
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
            _host.OnCarrierSurfaceAvailable(surface, new Surface(surface), width, height);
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
    /// 视频帧解码直出, 不经任何画质引擎。
    /// 界面层只负责界面与交互, 全部播放逻辑在这里。
    /// </summary>
    public sealed class VideoHost : IDisposable
    {
        private PlaybackCarrier? _carrier;
        private Surface? _viewSurface;      // 载体纹理就绪后的输出面
        private SurfaceTexture? _viewTexture;   // 载体纹理本体 (诊断与后续挂点备用)
        private int _viewW, _viewH;
        private KernelSession? _session;
        private readonly List<VideoItem> _playlist = new();
        private int _index = -1;
        private string? _currentPath;
        private bool _noHistoryOnce;        // 外部点播 (content:// 临时拷贝) 单次豁免: 不进最近播放、不留续播记录
        private string? _aspectMode;        // null=跟随片源 "16:9" "4:3"
        private Matrix? _lastAspectMatrix;  // v21 加固②: 最近一次有效比例矩阵 (换片空窗期沿用, 不回退恒等铺满)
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
        /// <summary>v20: 当前片源宽高比 (解码器就绪后有效; 未知为 0), 供播放页竖条落位推画面上沿。</summary>
        public double VideoAspect => _session?.VideoAspect ?? 0;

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
            // v21 (老板真机「偶发画面漂移」): 换面后补一次比例应用——回前台、列表返回续播等场景
            // 载体尺寸可能已变, 变换矩阵不重算会沿用旧值导致画面漂移; 换面/转屏路径已有 ApplyAspect, 这里补齐防御。
            ApplyAspect();
        }

        internal void OnCarrierSurfaceAvailable(SurfaceTexture texture, Surface surface, int width, int height)
        {
            _viewTexture = texture;
            _viewSurface = surface;
            _viewW = width;
            _viewH = height;
            LogLine($"载体面就绪: {width}x{height}"); // 诊断包（对角黑区排查）：视图几何落日志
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
            var carrier = _carrier;
            if (ctx == null || carrier == null) return;
            // 拷贝大文件是重 IO, 全程后台线程, 完成后回主线程起播 (UI 线程同步拷贝会 ANR)
            Task.Run(() =>
            {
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
                try
                {
                    using (var src = ctx.ContentResolver!.OpenInputStream(uri))
                    {
                        if (src == null) { NotifyStatus("读不到这个视频的内容"); return; }
                        using var dst = new FileStream(tmp.AbsolutePath, FileMode.Create);
                        src.CopyTo(dst);
                    }
                    _noHistoryOnce = true;
                    carrier.Post(() => PlayPath(tmp.AbsolutePath));
                }
                catch (Exception ex)
                {
                    LogLine($"外部视频拷贝失败: {ex.GetType().Name} {ex.Message}");
                    NotifyStatus("读不到这个视频的内容");
                }
            });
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
            var session = _session;
            if (LoopEnabled && _currentPath != null)
            {
                var path = _currentPath;
                var carrier = _carrier;
                if (carrier == null) return;
                // 回主线程重播: 与 UI 线程的 Stop/切集串行, 且会话已被换掉就不重播 (防 _session 竞争)
                carrier.Post(() => { if (ReferenceEquals(_session, session)) PlayPath(path); });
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
            if (c == null) return;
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
            if (c == null) return;
            // v21 加固① (老板拍板「偶发画面漂移」): 尺寸账以载体视图实时宽高为准, 纹理回调只作预告——
            // 首次回调可能给 0 或过期值, 原保护直接跳过, 矩阵停在恒等铺满等下次尺寸变化才跳正 (漂移形状根因)。
            int w = c.Width > 0 ? c.Width : _viewW;
            int h = c.Height > 0 ? c.Height : _viewH;
            if (w <= 0 || h <= 0) return;
            double videoAspect = _session?.VideoAspect ?? 0;
            if (videoAspect <= 0)
            {
                // v21 加固② (老板拍板): 换片空窗期片源比例未知, 沿用上一版矩阵不动作, 不回退恒等铺满
                if (_lastAspectMatrix != null) return;
                videoAspect = (double)w / h;
            }
            double target = _aspectMode switch
            {
                "16:9" => 16.0 / 9,
                "4:3" => 4.0 / 3,
                _ => videoAspect,   // 跟随片源
            };
            try
            {
                // 贴屏变换 (2026-12-05 真机"黑区+变形"终版口径): 载体视图总是把画面内容拉伸铺满
                // 整个视图, SetTransform 的矩阵作用在拉伸之后的视图坐标上 (真机三版同矩阵同显示实证)。
                // 所以正确做法不是映射缓冲坐标, 而是让矩阵把"铺满视图的内容"缩放回片源比例并居中:
                // 全视图 [0,W]x[0,H] → 目标区 (aspect-fit, 最大边铺满、另一边留黑边)。
                float dw = Math.Min((float)w, (float)(h * target));   // 目标区宽
                float dh = dw / (float)target;                                   // 目标区高
                var matrix = new Matrix();
                // Android Matrix 约定: pre=新变换先作用于坐标, post=后作用。
                // 要"先缩放后平移"(缩到目标区再搬到中心), 平移必须用 PostTranslate——
                // v16 用 PreTranslate 实际变成先平移后缩放, 居中偏移被缩放系数一起缩小
                // (竖屏 1034.5px→264.6px 画面顶到头, 横屏右偏 266.5→215px 右侧黑列), 真机截图逐像素实证。
                matrix.PostScale(dw / w, dh / h);              // 先把铺满内容缩到目标区
                matrix.PostTranslate((w - dw) / 2f, (h - dh) / 2f);   // 再平移到视图中心
                c.SetTransform(matrix);
                _lastAspectMatrix = matrix;   // v21 加固②: 留存最近一次有效矩阵, 换片空窗期沿用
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
            private readonly object _audioLock = new();   // _audio 字段的唯一闸门: 换轨/释放与音轨时钟读互斥
            private MediaCodecDecodeStation? _video;
            private AudioPlaybackStation? _audio;
            private Thread? _loop;
            private Surface? _surface;          // 当前输出面 (视图面)
            private volatile bool _paused;
            private volatile bool _stopped;
            private long _seekPendingUs = -1;
            private volatile float _speed = 1f;
            private long _durationUs;
            private long _lastVideoPtsUs;
            private long _anchorRealNs;         // 无音轨时的系统时钟锚点
            private long _anchorPtsUs;
            private bool _anchorSet;
            private bool _endNotified;
            private int _videoW, _videoH;
            private long _lastCapLogMs = long.MinValue;   // v19: 出帧封顶日志节流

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

            /// <summary>解码器输出缓冲尺寸 (纹理原始方向, 未转正)。</summary>
            public int BufferWidth => _video?.Width ?? 0;
            public int BufferHeight => _video?.Height ?? 0;
            public int BufferRotation => _video?.Rotation ?? 0;

            /// <summary>片源宽高比 (解码器就绪后有效; 未知为 0)。竖拍片源带 90/270 旋转时宽高对调。</summary>
            public double VideoAspect
            {
                get
                {
                    // v19: 输出尺寸未就绪时回退输入格式里的片源尺寸, 起播第一帧前比例就摆对,
                    // 不再出现"先按视图比例放一秒错误尺寸再跳正"
                    int w = _videoW, h = _videoH;
                    if (w <= 0 || h <= 0)
                    {
                        w = _video?.SourceWidth ?? 0;
                        h = _video?.SourceHeight ?? 0;
                    }
                    if (w <= 0 || h <= 0) return 0;
                    int rot = _video?.Rotation ?? 0;
                    return (rot == 90 || rot == 270) ? (double)h / w : (double)w / h;
                }
            }

            private long GetPositionUs()
            {
                // 音轨时钟: 锁内读完即出, 换轨/释放期间调用方在此排队, 不会摸到已释放的站
                lock (_audioLock)
                {
                    if (_audio is { } a && a.SelectedTrack >= 0) return a.CurrentPtsUs;
                }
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
                // v18: 出帧线程提到 AboveNormal——默认优先级在低端机上会被界面/系统线程饿出 10ms 级抖动
                _loop = new Thread(RunLoop) { IsBackground = true, Name = "TaoPlay-Video", Priority = ThreadPriority.AboveNormal };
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
                    // v19: 开站成功后立刻摆一次画面比例——片源尺寸在 TryOpen 就已从输入格式读出,
                    // 不必等第一帧解码出来才纠正, 消除出画瞬间的错误尺寸闪烁
                    _host.ApplyAspect();
                    long lastNotifyMs = -1;
                    while (!_cts.IsCancellationRequested)
                    {
                        if (_stopped) break;

                        // 安全点: 处理 seek (暂停态也要处理, 不借机改暂停状态)
                        long seekUs = Interlocked.Exchange(ref _seekPendingUs, -1);
                        if (seekUs >= 0)
                        {
                            _video.SeekTo(seekUs);
                            lock (_audioLock) { _audio?.SeekTo(seekUs); }
                            lock (_lock) { _anchorSet = false; _lastVideoPtsUs = seekUs; }
                        }

                        if (_paused)
                        {
                            Thread.Sleep(30);
                            continue;
                        }

                        // 出帧: 按音轨时钟调度渲染时刻
                        var frame = _video.PullFrame(10000, ScheduleRender);
                        if (frame is not null)
                        {
                            _lastVideoPtsUs = frame.PtsUs;
                            // 节奏闸 (2026-12-05 真机反馈"1.0 却倍速"根因): 主循环全速拉帧塞给解码器
                            // 定时渲染, 解码器渲染队列装不下就提前上屏=变相倍速。帧提前量超过 40ms
                            // 就等到剩 20ms 再拉下一帧, 在途帧不超 1-2 个, 速度死跟音轨时钟。
                            var aheadUs = (long)((frame.PtsUs - GetPositionUs()) * 1000 / Math.Max(_speed, 0.01f));
                            if (aheadUs > 40_000) Thread.Sleep((int)Math.Min(aheadUs - 20_000, 500_000) / 1000);
                            if (_video.Width > 0 && _video.Width != _videoW)
                            {
                                _videoW = _video.Width;
                                _videoH = _video.Height;
                                // 引擎接入 (2026-12-06): 解码器实际输出尺寸就绪, 源尺寸账灌引擎
                                // (契约「源是多少就以多少输入」; 输入格式账开站时已先灌, 这里按实际账修正)
                                if (_video.EngineSink is not null)
                                    AuraVideoEngine.Current.SetVideoSize(_video.Width, _video.Height);
                                // 解码缓冲已在开站 Configure 前钉到片源尺寸 (建池后改默认值不生效),
                                // 这里只补一次画面比例: 片源尺寸刚知道, 贴屏矩阵这才算得准。
                                _host.ApplyAspect();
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

                        // 结束判定: 视频出干 且 (无音轨 或 音频播完)
                        lock (_audioLock)
                        {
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

            /// <summary>渲染时刻调度 (v18 顿挫感终修): 不再依赖设备定时上屏——
            /// v17 把未来时刻交给 ReleaseOutputBuffer(renderAtNs), 实测此机型解码器不理会未来
            /// 时间戳立即上屏, 实际节奏退化成节奏闸 Thread.Sleep (±10-15ms 粒度, 对 33ms 帧间隔
            /// 误差 30-45%), 这就是平滑时钟修不掉顿挫的根因。
            /// 现改为: 到点前在本回调内混合等待 (粗睡+末段精化), 到点返回 0 让解码器立即上屏,
            /// 节拍完全由本线程掌握, 不赌任何设备行为。
            /// 等待中响应暂停/seek/停止, 控制指令不被卡; 单次等待封顶 200ms 防时钟停摆卡死出帧。</summary>
            private long ScheduleRender(long ptsUs)
            {
                var speed = Math.Max(_speed, 0.01f);
                long waitedMs = 0;
                while (!_cts.IsCancellationRequested)
                {
                    if (_paused || Interlocked.Read(ref _seekPendingUs) >= 0) break;
                    var aheadMs = (ptsUs - GetPositionUs()) / speed / 1000.0;
                    if (aheadMs <= 0.5) break;
                    if (waitedMs >= 200)
                    {
                        // v19: 封顶命中=时钟没跟上, 低频采样落日志供归因 (每 5 秒最多一条)
                        var nowMs = Environment.TickCount64;
                        if (nowMs - _lastCapLogMs >= 5000)
                        {
                            _lastCapLogMs = nowMs;
                            _host.LogLineSafe($"出帧等待封顶: aheadMs={aheadMs:F1} ptsUs={ptsUs}");
                        }
                        break;   // 时钟停摆保护: 最多等 200ms 就出帧
                    }
                    if (aheadMs > 3) { Thread.Sleep(2); waitedMs += 2; }
                    else if (aheadMs > 1) { Thread.Sleep(1); waitedMs += 1; }
                    else Thread.Sleep(0);          // 末段精化: 剩余不足 1ms, 让出切片即到点
                }
                return 0;   // 到点立即渲染, 不带未来时间戳
            }

            /// <summary>开站: 解码直出视图面。开站失败如实上报, 不静默。</summary>
            private void OpenStations()
            {
                var viewSurface = _surface;
                var audio = new AudioPlaybackStation();
                bool audioOk = audio.TryOpen(_path);
                if (audioOk && Math.Abs(_speed - 1f) > 0.01f)
                    audio.SetSpeed(_speed);   // 起播线程先于外部 SetSpeed 到这里时, 记住的倍速在这里补上 (V7)
                if (!audioOk) audio.Dispose();
                lock (_audioLock) { _audio = audioOk ? audio : null; }

                _video = new MediaCodecDecodeStation();
                Surface? decodeSurface = viewSurface;
                if (!_video.TryOpen(_path, decodeSurface))
                {
                    _video.Dispose();
                    _video = null;
                    return;
                }
                _durationUs = Math.Max(_video.DurationUs, audioOk ? audio.DurationUs : 0);
                // 引擎接入 (2026-12-06): 挂点在班时先把输入格式里的片源尺寸账灌引擎
                // (契约「源是多少就以多少输入」; 解码器实际输出尺寸就绪后按实际账修正)
                if (_video.EngineSink is not null)
                    AuraVideoEngine.Current.SetVideoSize(_video.SourceWidth, _video.SourceHeight);
                _host.LogLineSafe($"起播: {_path} 直出={(_video.EngineSink is null ? "是" : "否(引擎挂点在班)")} 音轨={(audioOk ? audio.SelectedTrack.ToString() : "无")}");
            }

            public void Pause()
            {
                _paused = true;
                lock (_audioLock) { _audio?.Pause(); }
            }

            public void Resume()
            {
                if (_stopped) return;
                _paused = false;
                lock (_audioLock) { _audio?.Resume(); }
            }

            public void SeekTo(long us)
            {
                if (_stopped) return;
                Interlocked.Exchange(ref _seekPendingUs, us);
                lock (_audioLock) { _audio?.SeekTo(us); }
            }

            public void SetSpeed(float speed)
            {
                _speed = speed;
                lock (_audioLock)
                {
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
            }

            /// <summary>热态换面: 切解码器出口。</summary>
            public void SetSurface(Surface? newSurface)
            {
                lock (_lock)
                {
                    _surface = newSurface;
                    if (newSurface is null)
                    {
                        // 摘面: 解码器同步停渲染——面已销毁还继续往里喂帧会崩 (V2)
                        _video?.MuteRender();
                        return;
                    }
                    _video?.SetOutputSurface(newSurface);
                }
            }

            /// <summary>音轨切换: 重开音频站, 播放位置续上 (视频解码器不动)。
            /// 旧站先在锁内摘除再锁外释放——音轨时钟读全程持锁, 不会摸到释放中的站 (V1/V14/D13)。</summary>
            public void SwitchAudioTrack(int trackIndex, long posMs)
            {
                Task.Run(() =>
                {
                    try
                    {
                        AudioPlaybackStation? old;
                        lock (_audioLock) { old = _audio; _audio = null; }
                        old?.Dispose();
                        var fresh = new AudioPlaybackStation();
                        if (fresh.TryOpen(_path, trackIndex))
                        {
                            fresh.SeekTo(posMs * 1000);
                            if (!_paused) fresh.Resume();
                            lock (_audioLock) { _audio = fresh; }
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
                lock (_audioLock)
                {
                    _audio?.Dispose();
                    _audio = null;
                }
                _video?.Dispose();
                _video = null;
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

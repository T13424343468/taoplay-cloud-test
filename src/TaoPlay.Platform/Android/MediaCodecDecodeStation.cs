using Android.Media;
using Android.Views;
using TaoPlay.Pipeline.Frames;
using PlatformLog = TaoPlay.Platform.PlatformLog;

namespace TaoPlay.Platform.Android;

/// <summary>解码站出帧回调。</summary>
public delegate void FrameDecoded(VideoFrame frame);

/// <summary>
/// MediaCodec 硬解封装（设计书平台层）：MediaExtractor 解容器 → MediaCodec 硬解 →
/// 帧号全局唯一（按片源顺序单调）。
/// 两种出口：配了输出面=直出渲染（ReleaseOutputBuffer render:true，像素不出解码器）；
/// 未配面=CPU 帧（YUV 负载拷出），交管线主路（引擎挂点/测试用）。
/// 冷门编码 MediaCodec 不支持时由上层切软解（软解封装另班落）。
/// </summary>
public sealed class MediaCodecDecodeStation : IDisposable
{
    /// <summary>视频挂点工厂（引擎接入 2026-12-06，契约「宿主保留原源→内核通道，引擎为第二通道」）：
    /// 宿主壳层装配注入；null=直出现状（引擎关）。工厂在班时 TryOpen 把解码器配到挂点中间面，
    /// 帧经挂点加工后出视图面；工厂返回 null/抛异常一律降级直出，播放永不被挂点挡住。</summary>
    public static Func<Surface, IEngineVideoSink?>? VideoSinkFactory { get; set; }

    // 引擎探针 (2026-12-06 老板令补齐全量落): 挂点失败/心跳超时自动摘引擎回直出, 30 秒冷却后重试。
    // 冷却账静态跨实例 (解码站随会话建焚, 实例账撑不起跨起播重试); TickCount 单调不受系统时间回拨影响。
    private static long _engineCooldownUntilMs;
    private const int EngineCooldownMs = 30_000;
    private const long HeartbeatTimeoutMs = 5_000;

    private MediaExtractor? _extractor;
    private MediaCodec? _codec;
    private Surface? _surface;
    private Surface? _viewSurface;   // 探针摘挂点热切回直出要用: TryOpen 时视图面被中间面覆盖, 原面另存
    private IEngineVideoSink? _engineSink;
    private bool _started;
    private long _frameNo;
    private readonly MediaCodec.BufferInfo _info = new();   // v18: 复用 BufferInfo, 每帧一次的分配砍掉 (GC 抖动防)
    private volatile bool _eosIn;
    private volatile bool _eosOut;
    private volatile bool _renderMuted;   // 摘面后置位: 解码照常, 出口帧不再渲染到已销毁的 surface

    /// <summary>引擎挂点在班读数（探针/诊断用；null=直出）。</summary>
    public IEngineVideoSink? EngineSink => _engineSink;

    /// <summary>选中的轨道索引。</summary>
    public int TrackIndex { get; private set; } = -1;

    public string? Mime { get; private set; }

    /// <summary>视频宽高（输出格式就绪后有效；未知为 0）。</summary>
    public int Width { get; private set; }
    public int Height { get; private set; }

    // 片源尺寸 (输入格式, TryOpen 即知): 起播第一帧前就能摆对画面比例, 修「出画瞬间错误尺寸一秒」
    private int _sourceW, _sourceH;
    public int SourceWidth => _sourceW;
    public int SourceHeight => _sourceH;

    /// <summary>容器旋转角（0/90/180/270；手机竖拍的片源常带 90/270，宽高需对调才算准比例）。</summary>
    public int Rotation { get; private set; }

    /// <summary>容器时长（微秒；容器未标时长为 0）。</summary>
    public long DurationUs { get; private set; }

    /// <summary>输入已喂完（提取器到尾）。</summary>
    public bool InputEnded => _eosIn;

    /// <summary>输出已排干（解码器吐出 EOS 标记）。</summary>
    public bool OutputEnded => _eosOut;

    /// <summary>提取器当前采样时间（微秒），供进度兜底。</summary>
    public long SampleTimeUs => _extractor?.SampleTime ?? 0;

    /// <summary>
    /// 打开源文件并配置硬解码器。返回 true=硬解就绪；false=该编码硬解不支持或打开失败（上层降级）。
    /// outputSurface 非空=直出渲染出口；空=CPU 帧出口。
    /// 打开全程兜异常：损坏文件/不支持格式一律安全返回 false，绝不把调用方带崩。
    /// </summary>
    public bool TryOpen(string path, Surface? outputSurface = null)
    {
        try
        {
            _surface = outputSurface;
            _extractor = new MediaExtractor();
            _extractor.SetDataSource(path);
            MediaFormat? format = null;
            for (int i = 0; i < _extractor.TrackCount; i++)
            {
                var f = _extractor.GetTrackFormat(i);
                var mime = f.GetString(MediaFormat.KeyMime) ?? "";
                if (mime.StartsWith("video/"))
                {
                    TrackIndex = i;
                    Mime = mime;
                    format = f;
                    break;
                }
            }
            if (format is null) return false;
            if (format.ContainsKey(MediaFormat.KeyDuration))
                DurationUs = format.GetLong(MediaFormat.KeyDuration);
            // 容器旋转角: 竖拍片源常带 90/270, 上层算比例时须对调宽高
            if (format.ContainsKey(MediaFormat.KeyRotation))
                Rotation = format.GetInteger(MediaFormat.KeyRotation);
            // v19: 起播第一帧前就暴露片源尺寸, 画面比例不必等首帧解码出来才摆正
            if (format.ContainsKey(MediaFormat.KeyWidth))
                _sourceW = format.GetInteger(MediaFormat.KeyWidth);
            if (format.ContainsKey(MediaFormat.KeyHeight))
                _sourceH = format.GetInteger(MediaFormat.KeyHeight);

            _extractor.SelectTrack(TrackIndex);

            var name = FindDecoder(Mime!);
            if (name is null) return false; // 无硬解，上层切软解

            // 诊断包（对角黑区排查 2026-12-05）：输入格式与解码器名落日志
            try
            {
                int iw = format.ContainsKey(MediaFormat.KeyWidth) ? format.GetInteger(MediaFormat.KeyWidth) : 0;
                int ih = format.ContainsKey(MediaFormat.KeyHeight) ? format.GetInteger(MediaFormat.KeyHeight) : 0;
                PlatformLog.W($"解码站诊断: mime={Mime} 输入={iw}x{ih} rot={Rotation} decoder={name}");
            }
            catch { /* 诊断日志不碍播放 */ }

            _codec = MediaCodec.CreateByCodecName(name);
            // 引擎挂点（2026-12-06 接入令）：工厂在班且配了输出面 → 解码器配挂点中间面,
            // 帧经挂点加工后出视图面; 工厂不班/返回 null/建挂点失败 → 原样直出视图面（第一道验收=直通零差异的引擎关路径）。
            if (outputSurface is not null && VideoSinkFactory is { } factory)
            {
                // 探针冷却账 (2026-12-06): 冷却期内不接挂点直出, 冷却过后下一次起播重试挂点
                bool cooling = Environment.TickCount64 < _engineCooldownUntilMs;
                if (!cooling)
                {
                    try
                    {
                        var sink = factory(outputSurface);
                        if (sink is not null)
                        {
                            _engineSink = sink;
                            _surface = sink.InputSurface;
                        }
                    }
                    catch (Exception ex)
                    {
                        PlatformLog.W($"引擎挂点创建失败降级直出: {ex.GetType().Name} {ex.Message}");
                        _engineSink = null;
                    }
                }
                else PlatformLog.W("引擎探针: 冷却期内跳过挂点, 本轮直出");
            }
            _viewSurface = outputSurface;   // 探针摘挂点热切回直出的目标面 (工厂覆盖 _surface 前的原面)
            _codec.Configure(format, _surface, null, MediaCodecConfigFlags.None);
            _codec.Start();
            _started = true;
            return true;
        }
        catch (Exception ex)
        {
            PlatformLog.W($"解码站打开失败({Path.GetFileName(path)}): {ex.GetType().Name} {ex.Message}");
            Dispose();
            return false;
        }
    }

    private static string? FindDecoder(string mime)
    {
        foreach (var info in new MediaCodecList(MediaCodecListKind.RegularCodecs).GetCodecInfos() ?? Array.Empty<MediaCodecInfo>())
        {
            if (!info.IsEncoder && info.GetSupportedTypes().Contains(mime, StringComparer.OrdinalIgnoreCase))
                return info.Name;
        }
        return null;
    }

    /// <summary>诊断包用：整型键安全取值，缺键/类型不符返回 "-"。</summary>
    private static string FmtKey(MediaFormat f, string key)
    {
        try { return f.ContainsKey(key) ? f.GetInteger(key).ToString() : "-"; }
        catch { return "-"; }
    }

    /// <summary>
    /// 拉取一帧（同步轮询）。输出帧带全局帧号与 PTS；无帧返回 null。
    /// 直出模式（配了面）：帧直接渲染到输出面，renderScheduler 把帧 PTS 换算成系统时刻
    /// （返回未来时刻=按时刻出帧做 A/V 同步；返回 0=立即出）；CPU 模式：像素负载取 ByteBuffer 拷贝。
    /// </summary>
    public VideoFrame? PullFrame(int timeoutUs = 10000, Func<long, long>? renderScheduler = null)
    {
        if (!_started || _codec is null) return null;
        ProbeEngineSink();   // 探针随出帧节拍轮询: 直出路径 _engineSink=null 近零开销

        // 喂输入
        if (!_eosIn)
        {
            var inBufId = _codec.DequeueInputBuffer(timeoutUs);
            if (inBufId >= 0)
            {
                var inBuf = _codec.GetInputBuffer(inBufId)!;
                var sampleSize = _extractor!.ReadSampleData(inBuf, 0);
                if (sampleSize < 0)
                {
                    _codec.QueueInputBuffer(inBufId, 0, 0, 0, MediaCodecBufferFlags.EndOfStream);
                    _eosIn = true;
                }
                else
                {
                    var pts = _extractor.SampleTime;
                    _codec.QueueInputBuffer(inBufId, 0, sampleSize, pts, MediaCodecBufferFlags.None);
                    _extractor.Advance();   // 读走一个样本必须推进, 否则永远重复同一个样本(画面冻在一帧的根因)
                }
            }
        }

        // 收输出 (BufferInfo 复用: DequeueOutputBuffer 每次全量覆写, 无跨帧残留)
        var info = _info;
        var outId = _codec.DequeueOutputBuffer(info, timeoutUs);
        if (outId < 0) return null;
        if ((info.Flags & MediaCodecBufferFlags.CodecConfig) != 0)
        {
            _codec.ReleaseOutputBuffer(outId, false);
            return null;
        }
        if ((info.Flags & MediaCodecBufferFlags.EndOfStream) != 0)
        {
            _codec.ReleaseOutputBuffer(outId, false);
            _eosOut = true;
            return null;
        }

        // 输出格式就绪时记下视频宽高（直出/CPU 两路都要）
        if (Width == 0)
        {
            try
            {
                var of = _codec.OutputFormat;
                if (of.ContainsKey(MediaFormat.KeyWidth)) Width = of.GetInteger(MediaFormat.KeyWidth);
                if (of.ContainsKey(MediaFormat.KeyHeight)) Height = of.GetInteger(MediaFormat.KeyHeight);
                // 诊断包（对角黑区排查 2026-12-05）：解码器实际输出格式全量落日志（裁切/步幅/色度）
                PlatformLog.W("解码站诊断: 输出格式 " +
                    $"decoder={_codec.Name} out={FmtKey(of, MediaFormat.KeyWidth)}x{FmtKey(of, MediaFormat.KeyHeight)} " +
                    $"crop=[{FmtKey(of, "crop-left")},{FmtKey(of, "crop-top")}," +
                    $"{FmtKey(of, "crop-right")},{FmtKey(of, "crop-bottom")}] " +
                    $"stride={FmtKey(of, MediaFormat.KeyStride)} sliceH={FmtKey(of, "slice-height")} " +
                    $"rot={FmtKey(of, MediaFormat.KeyRotation)} colorFormat={FmtKey(of, MediaFormat.KeyColorFormat)}");
            }
            catch (Exception ex) { PlatformLog.W($"解码站读输出格式失败: {ex.GetType().Name} {ex.Message}"); }
        }

        VideoFrame? frame = null;
        if (info.Size > 0)
        {
            if (_surface is not null)
            {
                // 直出：像素不出解码器。调度器给未来时刻=按时刻渲染（A/V 同步），否则立即渲染。
                // 渲染静音期 (面已摘): 一律不渲染, 防止往已销毁的 surface 喂帧崩溃
                long renderAtNs = 0;
                if (!_renderMuted)
                {
                    try { renderAtNs = renderScheduler?.Invoke(info.PresentationTimeUs) ?? 0; }
                    catch (Exception ex) { PlatformLog.W($"渲染调度异常: {ex.GetType().Name} {ex.Message}"); }
                }
                bool rendered = false;
                if (renderAtNs > 0)
                {
                    try { _codec.ReleaseOutputBuffer(outId, renderAtNs); rendered = true; }
                    catch (Exception ex) { PlatformLog.W($"解码站定时渲染失败: {ex.GetType().Name} {ex.Message}"); }
                }
                if (!rendered) _codec.ReleaseOutputBuffer(outId, !_renderMuted);
                frame = new VideoFrame(_frameNo++, info.PresentationTimeUs, Width, Height, FrameGrade.Off, ReadOnlyMemory<byte>.Empty);
            }
            else
            {
                var outBuf = _codec.GetOutputBuffer(outId);
                if (outBuf is not null)
                {
                    var payload = new byte[info.Size];
                    outBuf.Position(info.Offset);
                    outBuf.Get(payload, 0, info.Size);
                    frame = new VideoFrame(_frameNo++, info.PresentationTimeUs, Width, Height, FrameGrade.Off, payload);
                }
                _codec.ReleaseOutputBuffer(outId, false);
            }
        }
        else
        {
            _codec.ReleaseOutputBuffer(outId, false);
        }
        return frame;
    }

    /// <summary>
    /// 跳转到目标时刻（微秒）：提取器重定位 + 解码器 flush，后续 PullFrame 从新位置出帧。
    /// flush 后帧号继续单调（帧号是片源内序号，不与时间绑定）。
    /// </summary>
    public void SeekTo(long us)
    {
        if (!_started || _extractor is null || _codec is null) return;
        try
        {
            _extractor.SeekTo(us, MediaExtractorSeekTo.ClosestSync);
            _codec.Flush();
            _eosIn = false;
            _eosOut = false;
        }
        catch (Exception ex) { PlatformLog.W($"解码站seek失败: {ex.GetType().Name} {ex.Message}"); }
    }

    /// <summary>热态换输出面（API 23+）：回前台/载体重挂时把解码出口切到新面，不重建解码器。
    /// 引擎挂点在班时换的是挂点出口（解码器中间面不动）；换到非空面同时解除渲染静音。</summary>
    public bool SetOutputSurface(Surface surface)
    {
        if (!_started || _codec is null || _surface is null) return false;
        try
        {
            if (_engineSink is { } sink)
            {
                sink.SetOutputSurface(surface);
                if (surface is not null) _renderMuted = false;
                return true;
            }
            _codec.SetOutputSurface(surface);
            _surface = surface;
            if (surface is not null) _renderMuted = false;
            return true;
        }
        catch (Exception ex)
        {
            PlatformLog.W($"解码站换面失败: {ex.GetType().Name} {ex.Message}");
            return false;
        }
    }

    /// <summary>渲染静音（摘面配套）：面已销毁时解码照常跑，但出口帧不再渲染，
    /// 防止往已销毁的 surface 喂帧崩溃；新面挂上（SetOutputSurface 非空）自动解除。
    /// 引擎挂点在班时同步暂停挂点输出（null=保留最后帧不崩不抛）。</summary>
    public void MuteRender()
    {
        _renderMuted = true;
        try { _engineSink?.SetOutputSurface(null); }
        catch (Exception ex) { PlatformLog.W($"引擎挂点摘面异常: {ex.GetType().Name} {ex.Message}"); }
    }

    /// <summary>引擎探针 (2026-12-06 老板令补齐): 挂点失败/心跳超时自动摘引擎回直出, 30 秒冷却后
    /// 下一次起播重试挂点。随出帧节拍轮询 (PullFrame 每帧一拍), 不另起线程; 摘挂点热切回直出
    /// 视图面 (API 23+ setOutputSurface), 不重建解码器不出黑屏 (内核接入检查清单③同口径)。
    /// StageBusy (引擎内部阶段忙) 时心跳暂缓属正常, 不判超时。</summary>
    private void ProbeEngineSink()
    {
        var sink = _engineSink;
        if (sink is null) return;
        string? reason = null;
        try
        {
            if (sink.IsFailed) reason = "挂点失败(IsFailed)";
            else if (!sink.StageBusy && sink.HeartbeatAgeMs > HeartbeatTimeoutMs)
                reason = $"心跳超时({sink.HeartbeatAgeMs}ms>{HeartbeatTimeoutMs}ms)";
        }
        catch (Exception ex)
        {
            reason = $"探针读数异常: {ex.GetType().Name} {ex.Message}";
        }
        if (reason is null) return;
        PlatformLog.W($"引擎探针摘挂点回直出: {reason}, 冷却{EngineCooldownMs / 1000}s后重试");
        _engineCooldownUntilMs = Environment.TickCount64 + EngineCooldownMs;
        _engineSink = null;
        // 热切回直出: 渲染静音期 (面已摘) 不切面, 新面挂上时 SetOutputSurface 走直出分支
        if (!_renderMuted && _viewSurface is { } view)
        {
            try { _codec!.SetOutputSurface(view); _surface = view; }
            catch (Exception ex) { PlatformLog.W($"引擎探针热切直出失败: {ex.GetType().Name} {ex.Message}"); }
        }
        try { sink.Dispose(); }
        catch (Exception ex) { PlatformLog.W($"引擎探针释放挂点异常: {ex.GetType().Name} {ex.Message}"); }
    }

    public void Dispose()
    {
        if (_started) { try { _codec?.Stop(); } catch (Exception ex) { PlatformLog.W($"解码站停止异常: {ex.GetType().Name} {ex.Message}"); } }
        _codec?.Dispose();
        _extractor?.Dispose();
        try { _engineSink?.Dispose(); }
        catch (Exception ex) { PlatformLog.W($"引擎挂点释放异常: {ex.GetType().Name} {ex.Message}"); }
        _engineSink = null;
        _viewSurface = null;
        _codec = null;
        _extractor = null;
        _started = false;
        _eosIn = false;
        _eosOut = false;
    }
}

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
    private MediaExtractor? _extractor;
    private MediaCodec? _codec;
    private Surface? _surface;
    private bool _started;
    private long _frameNo;
    private volatile bool _eosIn;
    private volatile bool _eosOut;

    /// <summary>选中的轨道索引。</summary>
    public int TrackIndex { get; private set; } = -1;

    public string? Mime { get; private set; }

    /// <summary>视频宽高（输出格式就绪后有效；未知为 0）。</summary>
    public int Width { get; private set; }
    public int Height { get; private set; }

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
            _extractor.SelectTrack(TrackIndex);

            var name = FindDecoder(Mime!);
            if (name is null) return false; // 无硬解，上层切软解

            _codec = MediaCodec.CreateByCodecName(name);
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

    /// <summary>
    /// 拉取一帧（同步轮询）。输出帧带全局帧号与 PTS；无帧返回 null。
    /// 直出模式（配了面）：帧直接渲染到输出面，renderScheduler 把帧 PTS 换算成系统时刻
    /// （返回未来时刻=按时刻出帧做 A/V 同步；返回 0=立即出）；CPU 模式：像素负载取 ByteBuffer 拷贝。
    /// </summary>
    public VideoFrame? PullFrame(int timeoutUs = 10000, Func<long, long>? renderScheduler = null)
    {
        if (!_started || _codec is null) return null;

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

        // 收输出
        var info = new MediaCodec.BufferInfo();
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
            }
            catch (Exception ex) { PlatformLog.W($"解码站读输出格式失败: {ex.GetType().Name} {ex.Message}"); }
        }

        VideoFrame? frame = null;
        if (info.Size > 0)
        {
            if (_surface is not null)
            {
                // 直出：像素不出解码器。调度器给未来时刻=按时刻渲染（A/V 同步），否则立即渲染。
                long renderAtNs = 0;
                try { renderAtNs = renderScheduler?.Invoke(info.PresentationTimeUs) ?? 0; }
                catch (Exception ex) { PlatformLog.W($"渲染调度异常: {ex.GetType().Name} {ex.Message}"); }
                bool rendered = false;
                if (renderAtNs > 0)
                {
                    try { _codec.ReleaseOutputBuffer(outId, renderAtNs); rendered = true; }
                    catch (Exception ex) { PlatformLog.W($"解码站定时渲染失败: {ex.GetType().Name} {ex.Message}"); }
                }
                if (!rendered) _codec.ReleaseOutputBuffer(outId, true);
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

    /// <summary>热态换输出面（API 23+）：回前台/载体重挂时把解码出口切到新面，不重建解码器。</summary>
    public bool SetOutputSurface(Surface surface)
    {
        if (!_started || _codec is null || _surface is null) return false;
        try
        {
            _codec.SetOutputSurface(surface);
            _surface = surface;
            return true;
        }
        catch (Exception ex)
        {
            PlatformLog.W($"解码站换面失败: {ex.GetType().Name} {ex.Message}");
            return false;
        }
    }

    public void Dispose()
    {
        if (_started) { try { _codec?.Stop(); } catch (Exception ex) { PlatformLog.W($"解码站停止异常: {ex.GetType().Name} {ex.Message}"); } }
        _codec?.Dispose();
        _extractor?.Dispose();
        _codec = null;
        _extractor = null;
        _started = false;
        _eosIn = false;
        _eosOut = false;
    }
}

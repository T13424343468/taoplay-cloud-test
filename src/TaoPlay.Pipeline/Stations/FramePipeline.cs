using TaoPlay.Pipeline.Frames;
using TaoPlay.Pipeline.Persist;

namespace TaoPlay.Pipeline.Stations;

/// <summary>AI 站加工结果。</summary>
public sealed record AiOutcome(VideoFrame Frame, bool AiAlive);

/// <summary>
/// AI 站（设计书 03.②）：TaoAura ProcessFrame 逐帧增强，Governor 按帧耗时升降档。
/// AI 挂了跳过本站，帧原样下行（不吞帧）。平台无关：增强委托由平台层注入（JNI 零拷贝）。
/// </summary>
public sealed class AiStation
{
    private readonly Func<VideoFrame, VideoFrame> _enhance;
    private readonly Action<Exception>? _onFault;

    /// <summary>连续失败即判 AI 挂，跳过本站（帧原样下行）。</summary>
    public bool AiAlive { get; private set; } = true;

    public AiStation(Func<VideoFrame, VideoFrame> enhance, Action<Exception>? onFault = null)
    {
        _enhance = enhance;
        _onFault = onFault;
    }

    public AiOutcome Process(VideoFrame frame)
    {
        if (!AiAlive) return new AiOutcome(frame, false);
        try
        {
            return new AiOutcome(_enhance(frame), true);
        }
        catch (Exception ex)
        {
            AiAlive = false;
            _onFault?.Invoke(ex);
            return new AiOutcome(frame, false);
        }
    }
}

/// <summary>
/// 帧生命周期主路装配（设计书 03）：解码站出帧 → AI 站 → 引擎站收尾 → 渲染出口；
/// 增强后帧同步进落盘旁路。任何一站挂掉按冻结书口径降级，不吞帧。
/// </summary>
public sealed class FramePipeline
{
    private readonly AiStation _ai;
    private readonly SidecarPersistQueue _persist;

    public FramePipeline(AiStation ai, SidecarPersistQueue persist)
    {
        _ai = ai;
        _persist = persist;
    }

    /// <summary>主路处理一帧：AI 加工（挂则原样）→ 引擎收尾位（平台层挂点）→ 落盘旁路。</summary>
    public VideoFrame Submit(long videoId, VideoFrame decoded, Func<VideoFrame, VideoFrame>? engineFinish = null)
    {
        var ai = _ai.Process(decoded);
        var frame = ai.Frame;
        if (engineFinish is not null)
        {
            try { frame = engineFinish(frame); }
            catch (Exception ex) { PipelineLog.W($"引擎收尾挂，帧原样下行: {ex.Message}"); }
        }
        _persist.TryEnqueue(videoId, frame);
        return frame;
    }
}

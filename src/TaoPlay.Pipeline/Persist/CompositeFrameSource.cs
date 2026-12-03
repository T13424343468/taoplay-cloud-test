using TaoPlay.Pipeline.Frames;

namespace TaoPlay.Pipeline.Persist;

/// <summary>原片帧读取契约（平台层实现：容器解包取原帧）。</summary>
public interface ISourceFrameReader
{
    /// <summary>读原片某帧（未增强路径）。</summary>
    VideoFrame ReadOriginal(long videoId, long frameNo);
}

/// <summary>
/// 合成视图（播放器读帧逻辑，设计书 04.2）：
/// 先查索引——有增强记录读侧车，无记录读原片；
/// 跳回已增强区直接播增强帧，跳过部分播原片，看到再增强——乱序观看与 seek 就此打通。
/// </summary>
public sealed class CompositeFrameSource
{
    private readonly IFrameIndexStore _index;
    private readonly ISourceFrameReader _source;
    private readonly Func<long, long, FrameGrade, ReadOnlyMemory<byte>> _readSidecar;

    public CompositeFrameSource(
        IFrameIndexStore index,
        ISourceFrameReader source,
        Func<long, long, FrameGrade, ReadOnlyMemory<byte>> readSidecar)
    {
        _index = index;
        _source = source;
        _readSidecar = readSidecar;
    }

    /// <summary>取播放帧：增强命中读侧车，否则读原片。</summary>
    public VideoFrame GetFrame(long videoId, long frameNo)
    {
        var entry = _index.Get(videoId, frameNo);
        if (entry is not null && entry.State == FrameState.Written)
        {
            var payload = _readSidecar(videoId, frameNo, entry.Grade);
            // pts 语义保留：增强帧与原帧同时间轴，pts 随索引持久化，不拿落盘时间冒充显示时间戳。
            return new VideoFrame(frameNo, entry.PtsUs, 0, 0, entry.Grade, payload);
        }
        return _source.ReadOriginal(videoId, frameNo);
    }
}

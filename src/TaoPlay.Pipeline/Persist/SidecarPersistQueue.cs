using System.Collections.Concurrent;
using System.Security.Cryptography;
using TaoPlay.Pipeline.Frames;

namespace TaoPlay.Pipeline.Persist;

/// <summary>索引中的一帧记录。</summary>
public sealed record FrameIndexEntry(
    long VideoId,
    long FrameNo,
    FrameState State,
    FrameGrade Grade,
    long SideOffset,
    long SideLength,
    string Checksum,
    long PtsUs,
    long UpdatedAtUnixMs);

/// <summary>
/// 帧级索引存储契约（设计书 frames 表）。实现方：平台层 SQLite。
/// 幂等靠 State 位与 Checksum；侧车原子写=先写侧车、后改索引。
/// </summary>
public interface IFrameIndexStore
{
    /// <summary>查一帧：命中返回记录，未增强返回 null。</summary>
    FrameIndexEntry? Get(long videoId, long frameNo);

    /// <summary>登记/更新一帧（侧车写成功后调用）。</summary>
    void Put(FrameIndexEntry entry);

    /// <summary>删除影片全部索引（删片同步清理，不留死数据）。</summary>
    void DeleteVideo(long videoId);
}

/// <summary>侧车文件写入契约（平台层实现：原名+.taoside 文件）。</summary>
public interface ISidecarFileWriter
{
    /// <summary>追加一帧，返回 (偏移, 长度)。实现须崩溃安全：先写数据与校验，成功后才可登记索引。</summary>
    (long Offset, long Length) Append(long videoId, long frameNo, ReadOnlyMemory<byte> payload);
}

/// <summary>
/// 落盘站旁路：独立写线程消费增强帧，写侧车→登记索引。
/// 队列有界；满或写不动时安全丢弃待写帧并标注（丢弃帧保持原样，可重看再增强），绝不阻塞播放主路。
/// </summary>
public sealed class SidecarPersistQueue : IDisposable
{
    private readonly record struct WorkItem(long VideoId, VideoFrame Frame);

    private readonly BlockingCollection<WorkItem> _queue;
    private readonly IFrameIndexStore _index;
    private readonly ISidecarFileWriter _sidecar;
    private readonly Thread _worker;
    private readonly CancellationTokenSource _cts = new();

    /// <summary>已持久化帧数。</summary>
    public long PersistedCount => Interlocked.Read(ref _persisted);

    /// <summary>因队列满被安全丢弃的帧数（丢弃=该帧保持原样，不丢已看进度）。</summary>
    public long DroppedCount => Interlocked.Read(ref _dropped);

    private long _persisted;
    private long _dropped;

    public SidecarPersistQueue(IFrameIndexStore index, ISidecarFileWriter sidecar, int capacity = 256)
    {
        _index = index;
        _sidecar = sidecar;
        _queue = new BlockingCollection<WorkItem>(capacity);
        _worker = new Thread(Loop) { IsBackground = true, Name = "taoplay-sidecar-writer" };
        _worker.Start();
    }

    /// <summary>入队一帧待落盘。非阻塞：队列满立即丢弃并计数，不等待、不卡播放。</summary>
    public bool TryEnqueue(long videoId, VideoFrame frame)
    {
        var item = new WorkItem(videoId, frame);
        if (_queue.IsAddingCompleted) return false;
        if (!_queue.TryAdd(item))
        {
            Interlocked.Increment(ref _dropped);
            return false;
        }
        return true;
    }

    private void Loop()
    {
        foreach (var item in _queue.GetConsumingEnumerable(_cts.Token))
        {
            try
            {
                var existing = _index.Get(item.VideoId, item.Frame.FrameNo);
                if (existing is not null && existing.State == FrameState.Written)
                {
                    // 幂等：同一帧不重复写、已增强帧不二次增强。
                    continue;
                }

                var (offset, length) = _sidecar.Append(item.VideoId, item.Frame.FrameNo, item.Frame.Payload);
                _index.Put(new FrameIndexEntry(
                    item.VideoId, item.Frame.FrameNo, FrameState.Written, item.Frame.Grade,
                    offset, length, Checksum(item.Frame.Payload), item.Frame.PtsUs,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                Interlocked.Increment(ref _persisted);
            }
            catch (Exception ex)
            {
                // 单帧写失败不拖垮写线程：该帧保持原样（无索引记录即读原片），后续重看可再增强。
                PipelineLog.W($"落盘单帧写失败: {ex.Message}");
                Interlocked.Increment(ref _dropped);
            }
        }
    }

    /// <summary>停止写线程：等待已入队帧写完（断电/中断已看帧不丢的收尾口）。</summary>
    public void CompleteAndWait(int timeoutMs = 5000)
    {
        _queue.CompleteAdding();
        _worker.Join(timeoutMs);
    }

    public void Dispose()
    {
        Safe.Run(() => _queue.CompleteAdding(), "写队列收尾");
        _cts.Cancel();
        _cts.Dispose();
        _queue.Dispose();
    }

    public static string Checksum(ReadOnlyMemory<byte> payload)
    {
        var hash = SHA256.HashData(payload.Span);
        return Convert.ToHexString(hash[..16]);
    }
}

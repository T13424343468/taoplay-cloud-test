using TaoPlay.Pipeline.Frames;
using TaoPlay.Pipeline.Persist;
using TaoPlay.Pipeline.Stations;
using Xunit;

public class SidecarPersistQueueTests
{
    private sealed class MemIndex : IFrameIndexStore
    {
        public Dictionary<(long, long), FrameIndexEntry> Rows = new();
        public FrameIndexEntry? Get(long videoId, long frameNo)
            => Rows.TryGetValue((videoId, frameNo), out var e) ? e : null;
        public void Put(FrameIndexEntry entry) => Rows[(entry.VideoId, entry.FrameNo)] = entry;
        public void DeleteVideo(long videoId) { }
    }

    private sealed class MemSidecar : ISidecarFileWriter
    {
        public long Cursor;
        public List<(long FrameNo, byte[] Payload)> Written = new();
        public (long, long) Append(long videoId, long frameNo, ReadOnlyMemory<byte> payload)
        {
            Written.Add((frameNo, payload.ToArray()));
            var off = Cursor; Cursor += payload.Length;
            return (off, payload.Length);
        }
    }

    private static VideoFrame F(long no, byte tag) => new(no, no * 33, 16, 16, FrameGrade.A, new byte[] { tag });

    [Fact]
    public void 写过的帧不重复写_幂等()
    {
        var idx = new MemIndex(); var sc = new MemSidecar();
        using var q = new SidecarPersistQueue(idx, sc);
        Assert.True(q.TryEnqueue(1, F(7, 1)));
        SpinWait.SpinUntil(() => q.PersistedCount == 1, 5000);   // 等第一帧写完
        Assert.True(q.TryEnqueue(1, F(7, 2)));                   // 已写帧再入队
        q.CompleteAndWait();
        Assert.Single(sc.Written);                               // 只写一次
        Assert.Equal(1, q.PersistedCount);
    }

    [Fact]
    public void 队列满安全丢弃_不阻塞()
    {
        var idx = new MemIndex(); var sc = new MemSidecar();
        using var q = new SidecarPersistQueue(idx, sc, capacity: 2);
        for (long i = 0; i < 50; i++) q.TryEnqueue(1, F(i, 9));
        q.CompleteAndWait(10000);
        Assert.True(Persisted(q) + Dropped(q) == 50); // 每帧要么落盘要么安全丢弃
        Assert.True(Dropped(q) > 0);                  // 有界队列必丢弃
    }

    [Fact]
    public void 写失败帧保持原样_不拖垮写线程()
    {
        var idx = new MemIndex();
        using var q = new SidecarPersistQueue(idx, new BoomSidecar());
        q.TryEnqueue(1, F(1, 1));
        q.TryEnqueue(1, F(2, 2));
        q.CompleteAndWait();
        Assert.Equal(2, Dropped(q)); // 两帧都安全丢弃，线程活着
        Assert.Equal(0, Persisted(q));
    }

    [Fact]
    public void 索引登记带档位与校验()
    {
        var idx = new MemIndex(); var sc = new MemSidecar();
        using var q = new SidecarPersistQueue(idx, sc);
        q.TryEnqueue(3, F(9, 5));
        q.CompleteAndWait();
        var e = idx.Get(3, 9);
        Assert.NotNull(e);
        Assert.Equal(FrameState.Written, e!.State);
        Assert.Equal(FrameGrade.A, e.Grade);
        Assert.Equal(SidecarPersistQueue.Checksum(new byte[] { 5 }), e.Checksum);
    }

    [Fact]
    public void 合成视图_增强命中读侧车_未增强读原片()
    {
        var idx = new MemIndex(); var sc = new MemSidecar();
        using var q = new SidecarPersistQueue(idx, sc);
        q.TryEnqueue(1, F(10, 7));
        q.CompleteAndWait();

        var src = new FakeSource();
        var view = new CompositeFrameSource(idx, src, (v, f, g) => new byte[] { 0xEE });
        var hit = view.GetFrame(1, 10);
        Assert.Equal(FrameGrade.A, hit.Grade);   // 命中侧车
        Assert.Equal(0, src.Hits);

        var miss = view.GetFrame(1, 11);
        Assert.Equal(1, src.Hits);               // 未增强读原片
        Assert.Equal(FrameGrade.Off, miss.Grade);
    }

    private sealed class BoomSidecar : ISidecarFileWriter
    {
        public (long, long) Append(long v, long f, ReadOnlyMemory<byte> p) => throw new IOException("disk full");
    }

    private sealed class FakeSource : ISourceFrameReader
    {
        public int Hits;
        public VideoFrame ReadOriginal(long v, long f) { Hits++; return new VideoFrame(f, 0, 0, 0, FrameGrade.Off, new byte[] { 1 }); }
    }

    private static long Persisted(SidecarPersistQueue q) => q.PersistedCount;
    private static long Dropped(SidecarPersistQueue q) => q.DroppedCount;
}

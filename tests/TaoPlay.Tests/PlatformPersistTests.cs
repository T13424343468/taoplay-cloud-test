using TaoPlay.Pipeline.Frames;
using TaoPlay.Pipeline.Persist;
using TaoPlay.Platform.Persist;
using Xunit;

public class PlatformPersistTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "taoplay2-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    [Fact]
    public void SQLite索引_写入读取更新幂等()
    {
        using var idx = new SqliteFrameIndex(Path.Combine(_dir, "idx.db"));
        Assert.Null(idx.Get(1, 100));

        idx.Put(new FrameIndexEntry(1, 100, FrameState.Written, FrameGrade.B, 32, 999, "AB12", 50000, 1234567890));
        var e = idx.Get(1, 100);
        Assert.NotNull(e);
        Assert.Equal(FrameGrade.B, e!.Grade);
        Assert.Equal(32, e.SideOffset);
        Assert.Equal(999, e.SideLength);
        Assert.Equal(50000, e.PtsUs);

        idx.Put(new FrameIndexEntry(1, 100, FrameState.Written, FrameGrade.S, 32, 888, "AB12", 50000, 1234567891));
        Assert.Equal(FrameGrade.S, idx.Get(1, 100)!.Grade); // 覆盖更新

        idx.DeleteVideo(1);
        Assert.Null(idx.Get(1, 100));
    }

    [Fact]
    public void 侧车文件_头与帧记录_崩溃安全追加()
    {
        var video = Path.Combine(_dir, "片1.mp4");
        Directory.CreateDirectory(_dir);
        File.WriteAllBytes(video, new byte[] { 1 });

        using (var w = new SidecarFileWriter(video, 7))
        {
            var (o1, l1) = w.Append(7, 1, new byte[] { 0xAA, 0xBB });
            var (o2, l2) = w.Append(7, 2, new byte[] { 0xCC });
            Assert.Equal(32, o1);           // 头 32 字节
            Assert.Equal(o1 + l1, o2);      // 顺序追加
        }

        var bytes = File.ReadAllBytes(video + ".taoside");
        Assert.Equal("TAOSIDE1", System.Text.Encoding.ASCII.GetString(bytes, 0, 8));
        Assert.True(bytes.Length > 32);

        // 重开文件：续写不重写头
        using (var w = new SidecarFileWriter(video, 7))
        {
            var (o3, _) = w.Append(7, 3, new byte[] { 0xDD });
            Assert.Equal(bytes.Length, o3); // 游标接续
        }
    }

    [Fact]
    public void 旁路队列接SQLite与侧车_端到端落盘()
    {
        var video = Path.Combine(_dir, "片2.mp4");
        Directory.CreateDirectory(_dir);
        File.WriteAllBytes(video, new byte[] { 1 });
        using var idx = new SqliteFrameIndex(Path.Combine(_dir, "idx2.db"));
        using var side = new SidecarFileWriter(video, 9);
        using var q = new SidecarPersistQueue(idx, side);

        for (long i = 1; i <= 20; i++)
        {
            q.TryEnqueue(9, new VideoFrame(i, i * 33, 16, 16, FrameGrade.A, new byte[] { (byte)i }));
        }
        q.CompleteAndWait();

        Assert.Equal(20, q.PersistedCount);
        for (long i = 1; i <= 20; i++)
        {
            var e = idx.Get(9, i);
            Assert.NotNull(e);
            Assert.Equal(FrameState.Written, e!.State);
        }
        // 合成视图命中
        var view = new CompositeFrameSource(idx,
            new FakeSrc(), (v, f, g) => new byte[] { 0xEE });
        Assert.Equal(FrameGrade.A, view.GetFrame(9, 5).Grade);
    }

    private sealed class FakeSrc : ISourceFrameReader
    {
        public VideoFrame ReadOriginal(long v, long f) => new(f, 0, 0, 0, FrameGrade.Off, new byte[] { 1 });
    }
}

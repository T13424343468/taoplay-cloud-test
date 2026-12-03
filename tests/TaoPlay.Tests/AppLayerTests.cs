using TaoPlay.App;
using Xunit;

public class PlaybackSessionTests
{
    [Fact]
    public void 状态机_打开到播放到暂停()
    {
        var s = new PlaybackSession();
        s.Open(100_000);
        Assert.Equal(PlaybackState.Preparing, s.State);
        s.MarkReady();
        Assert.Equal(PlaybackState.Playing, s.State);
        Assert.True(s.Pause());
        Assert.Equal(PlaybackState.Paused, s.State);
        Assert.False(s.Pause()); // 暂停态不能再暂停
    }

    [Fact]
    public void Seek_落点夹紧并回播放态()
    {
        var s = new PlaybackSession();
        s.Open(100_000); s.MarkReady();
        Assert.True(s.SeekTo(500_000));
        Assert.Equal(100_000, s.PositionUs); // 超时长夹紧
        Assert.Equal(PlaybackState.Playing, s.State);
        Assert.True(s.SeekTo(30_000));
        Assert.Equal(30_000, s.PositionUs);
    }

    [Fact]
    public void 倍速_档位表内可设_表外拒绝()
    {
        var s = new PlaybackSession();
        Assert.True(s.SetSpeed(2.0f));
        Assert.Equal(2.0f, s.Speed);
        Assert.False(s.SetSpeed(1.7f)); // 非档位
        Assert.Equal(2.0f, s.Speed);
    }

    [Fact]
    public void 退出即存续播点()
    {
        long? saved = null;
        var s = new PlaybackSession((pos) => saved = pos);
        s.Open(100_000); s.MarkReady(); s.Tick(42_000);
        s.Pause();
        Assert.Equal(42_000, saved);
        s.Tick(90_000); // 暂停态不推进
        Assert.Equal(42_000, s.PositionUs);
        s.Close();
        Assert.Equal(PlaybackState.Idle, s.State);
    }

    [Fact]
    public void 画中画_进出迁移()
    {
        var s = new PlaybackSession();
        Assert.False(s.EnterPip()); // 未播放不能进
        s.Open(100_000); s.MarkReady();
        Assert.True(s.EnterPip());
        Assert.Equal(PlaybackState.PictureInPicture, s.State);
        s.Tick(50_000); // 画中画仍推进
        Assert.Equal(50_000, s.PositionUs);
        Assert.True(s.ExitPip());
        Assert.Equal(PlaybackState.Playing, s.State);
    }
}

public class MediaLibraryTests
{
    private sealed class FakeProbe : IVideoProbe
    {
        public VideoItem? Probe(string path, long size, long mtime, long id)
            => path.EndsWith(".mp4") ? new VideoItem(id, path, size, mtime, 1, 1, 1, "h264") : null;
    }

    [Fact]
    public void 扫描_去重_隐藏路径_非视频()
    {
        var lib = new MediaLibrary(new FakeProbe());
        var report = lib.Scan(new[]
        {
            ("/a/片1.mp4", 100L, 1L),
            ("/a/片1.mp4", 100L, 1L),      // 重复
            ("/a/.隐藏/片2.mp4", 100L, 1L), // 隐藏目录
            ("/a/说明.txt", 10L, 1L),       // 非视频
            ("/a/片3.mp4", 200L, 2L),
        });
        Assert.Equal(2, report.Added);
        Assert.Equal(1, report.SkippedDuplicate);
        Assert.Equal(1, report.SkippedHidden);
        Assert.Equal(1, report.SkippedNonVideo);
    }

    [Fact]
    public void 删除影片_同步清理()
    {
        var lib = new MediaLibrary(new FakeProbe());
        lib.Scan(new[] { ("/a/片1.mp4", 100L, 1L) });
        var id = lib.Items.First().Id;
        Assert.True(lib.Remove(id));
        Assert.False(lib.Remove(id));
    }

    [Fact]
    public void 隐藏路径判定_点开头目录()
    {
        Assert.True(MediaLibrary.IsHidden("/a/.trash/x.mp4"));
        Assert.False(MediaLibrary.IsHidden("/a/trash/x.mp4"));
        Assert.False(MediaLibrary.IsHidden("/a/x.mp4"));
    }
}

public class ResumeStoreTests
{
    [Fact]
    public void 存取续播点()
    {
        var store = new MemoryResumeStore();
        Assert.Null(store.GetPositionUs(1));
        store.SavePosition(1, 88_000, 1000);
        Assert.Equal(88_000, store.GetPositionUs(1));
    }
}

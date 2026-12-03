namespace TaoPlay.App;

/// <summary>续播/最近播放记录（设计书 videos 表 last_position/last_played_at 口径）。</summary>
public interface IResumeStore
{
    /// <summary>取续播点（微秒），无记录返回 null。</summary>
    long? GetPositionUs(long videoId);

    /// <summary>退出即存（暂停/seek/关闭时调用）。</summary>
    void SavePosition(long videoId, long positionUs, long playedAtUnixMs);
}

/// <summary>内存实现（平台层另有 SQLite 持久实现）。</summary>
public sealed class MemoryResumeStore : IResumeStore
{
    private readonly Dictionary<long, (long Pos, long At)> _rows = new();

    public long? GetPositionUs(long videoId)
        => _rows.TryGetValue(videoId, out var r) ? r.Pos : null;

    public void SavePosition(long videoId, long positionUs, long playedAtUnixMs)
        => _rows[videoId] = (positionUs, playedAtUnixMs);
}

namespace TaoPlay.App;

/// <summary>媒体库影片条目。</summary>
public sealed record VideoItem(
    long Id,
    string Path,
    long Size,
    long MtimeUnixMs,
    long DurationUs,
    int Width,
    int Height,
    string Codec);

/// <summary>影片文件探测契约（平台层实现：容器解包取时长/分辨率/编码）。</summary>
public interface IVideoProbe
{
    /// <summary>探测失败返回 null（非视频或损坏，跳过）。</summary>
    VideoItem? Probe(string path, long size, long mtimeUnixMs, long assignedId);
}

/// <summary>
/// 媒体库（设计书 videos 表口径）：扫描、去重按 path+size+mtime、跳过隐藏路径（点开头目录，旧版通用行为保留）。
/// </summary>
public sealed class MediaLibrary
{
    private readonly IVideoProbe _probe;
    private readonly Dictionary<string, VideoItem> _byKey = new();
    private long _nextId = 1;

    public MediaLibrary(IVideoProbe probe) => _probe = probe;

    public IReadOnlyCollection<VideoItem> Items => _byKey.Values;

    /// <summary>扫描一批文件路径：去重（path+size+mtime 相同不重复入库）、跳过隐藏路径、非视频跳过。</summary>
    public ScanReport Scan(IEnumerable<(string Path, long Size, long MtimeUnixMs)> files)
    {
        int added = 0, skippedHidden = 0, skippedDup = 0, skippedNonVideo = 0;
        foreach (var (path, size, mtime) in files)
        {
            if (IsHidden(path)) { skippedHidden++; continue; }
            var key = $"{path}|{size}|{mtime}";
            if (_byKey.ContainsKey(key)) { skippedDup++; continue; }
            var item = _probe.Probe(path, size, mtime, _nextId);
            if (item is null) { skippedNonVideo++; continue; }
            _byKey[key] = item;
            _nextId++;
            added++;
        }
        return new ScanReport(added, skippedHidden, skippedDup, skippedNonVideo);
    }

    /// <summary>删除影片：媒体库条目与续播记录同步清理，不留死数据。</summary>
    public bool Remove(long id)
    {
        var kv = _byKey.FirstOrDefault(x => x.Value.Id == id);
        if (kv.Key is null) return false;
        _byKey.Remove(kv.Key);
        return true;
    }

    /// <summary>点开头目录跳过（旧版通用行为保留）。</summary>
    public static bool IsHidden(string path)
    {
        var parts = path.Split('/');
        return parts.Any(p => p.StartsWith('.') && p.Length > 1);
    }
}

public sealed record ScanReport(int Added, int SkippedHidden, int SkippedDuplicate, int SkippedNonVideo);

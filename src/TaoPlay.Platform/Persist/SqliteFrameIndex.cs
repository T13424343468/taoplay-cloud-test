using Microsoft.Data.Sqlite;
using TaoPlay.Pipeline.Frames;
using TaoPlay.Pipeline.Persist;

namespace TaoPlay.Platform.Persist;

/// <summary>
/// 帧级索引 SQLite 实现（设计书 frames 表）：主键 (video_id, frame_no)，
/// 幂等靠 state 位与 checksum；高频逐帧更新由上层旁路队列批量驱动，不逐帧开连接。
/// </summary>
public sealed class SqliteFrameIndex : IFrameIndexStore, IDisposable
{
    private readonly SqliteConnection _conn;

    public SqliteFrameIndex(string dbPath)
    {
        var dir = Path.GetDirectoryName(dbPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        _conn = new SqliteConnection($"Data Source={dbPath}");
        _conn.Open();
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS frames (
                video_id INTEGER NOT NULL,
                frame_no INTEGER NOT NULL,
                state INTEGER NOT NULL,
                grade INTEGER NOT NULL,
                side_offset INTEGER NOT NULL,
                side_length INTEGER NOT NULL,
                checksum TEXT NOT NULL,
                pts_us INTEGER NOT NULL DEFAULT 0,
                updated_at INTEGER NOT NULL,
                PRIMARY KEY (video_id, frame_no)
            );
            CREATE TABLE IF NOT EXISTS videos (
                id INTEGER PRIMARY KEY,
                path TEXT NOT NULL,
                size INTEGER NOT NULL,
                mtime INTEGER NOT NULL,
                duration INTEGER NOT NULL,
                width INTEGER NOT NULL,
                height INTEGER NOT NULL,
                codec TEXT NOT NULL,
                last_position INTEGER NOT NULL DEFAULT 0,
                last_played_at INTEGER NOT NULL DEFAULT 0
            );
            """;
        cmd.ExecuteNonQuery();
        // 旧库迁移：pts_us 列补齐（增强帧播放时间戳随索引持久化）。
        using var migrate = _conn.CreateCommand();
        migrate.CommandText = "ALTER TABLE frames ADD COLUMN pts_us INTEGER NOT NULL DEFAULT 0";
        try { migrate.ExecuteNonQuery(); }
        catch (SqliteException) { /* 列已存在，正常 */ }
    }

    public FrameIndexEntry? Get(long videoId, long frameNo)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT state, grade, side_offset, side_length, checksum, pts_us, updated_at FROM frames WHERE video_id=@v AND frame_no=@f";
        cmd.Parameters.AddWithValue("@v", videoId);
        cmd.Parameters.AddWithValue("@f", frameNo);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        return new FrameIndexEntry(
            videoId, frameNo,
            (FrameState)r.GetInt64(0), (FrameGrade)r.GetInt64(1),
            r.GetInt64(2), r.GetInt64(3), r.GetString(4), r.GetInt64(5), r.GetInt64(6));
    }

    public void Put(FrameIndexEntry e)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO frames (video_id, frame_no, state, grade, side_offset, side_length, checksum, pts_us, updated_at)
            VALUES (@v, @f, @s, @g, @o, @l, @c, @p, @u)
            ON CONFLICT (video_id, frame_no) DO UPDATE SET
                state=@s, grade=@g, side_offset=@o, side_length=@l, checksum=@c, pts_us=@p, updated_at=@u
            """;
        cmd.Parameters.AddWithValue("@v", e.VideoId);
        cmd.Parameters.AddWithValue("@f", e.FrameNo);
        cmd.Parameters.AddWithValue("@s", (long)e.State);
        cmd.Parameters.AddWithValue("@g", (long)e.Grade);
        cmd.Parameters.AddWithValue("@o", e.SideOffset);
        cmd.Parameters.AddWithValue("@l", e.SideLength);
        cmd.Parameters.AddWithValue("@c", e.Checksum);
        cmd.Parameters.AddWithValue("@p", e.PtsUs);
        cmd.Parameters.AddWithValue("@u", e.UpdatedAtUnixMs);
        cmd.ExecuteNonQuery();
    }

    public void DeleteVideo(long videoId)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "DELETE FROM frames WHERE video_id=@v";
        cmd.Parameters.AddWithValue("@v", videoId);
        cmd.ExecuteNonQuery();
    }

    public void Dispose() => _conn.Dispose();
}

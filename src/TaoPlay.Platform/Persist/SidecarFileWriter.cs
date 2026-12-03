using System.Buffers.Binary;
using System.Security.Cryptography;
using TaoPlay.Pipeline.Persist;

namespace TaoPlay.Platform.Persist;

/// <summary>
/// 侧车文件写入（设计书 .taoside 口径）：与原片同目录，原名+.taoside。
/// 文件头 32 字节：magic "TAOSIDE1" + videoId + 格式版本；帧记录 = 帧号(8) + 档位(1) + 长度(4) + 校验(16) + 负载。
/// 崩溃安全：先追加数据并 flush，成功后才由上层登记索引；索引无记录的残尾数据启动时按垃圾回收。
/// </summary>
public sealed class SidecarFileWriter : ISidecarFileWriter, IDisposable
{
    private const int HeaderSize = 32;
    private static readonly byte[] Magic = "TAOSIDE1"u8.ToArray();

    private readonly FileStream _fs;
    private readonly object _lock = new();
    private long _cursor = HeaderSize;

    public string FilePath { get; }

    public SidecarFileWriter(string videoPath, long videoId)
    {
        FilePath = videoPath + ".taoside";
        var existed = File.Exists(FilePath) && new FileInfo(FilePath).Length >= HeaderSize;
        _fs = new FileStream(FilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        if (existed && !HeaderMatches(videoId))
        {
            // 头不符（残尾/异源/损坏）：按新文件重写头，索引无记录的旧数据按垃圾回收口径自愈。
            PlatformLog.W($"侧车头校验不符，重写头: {FilePath}");
            _fs.SetLength(0);
            existed = false;
        }
        if (!existed)
        {
            Span<byte> header = stackalloc byte[HeaderSize];
            Magic.CopyTo(header);
            BinaryPrimitives.WriteInt64LittleEndian(header[8..], videoId);
            BinaryPrimitives.WriteInt32LittleEndian(header[16..], 1); // format version
            _fs.Write(header);
            _fs.Flush();
            _cursor = HeaderSize;
        }
        else
        {
            _cursor = _fs.Length;
            _fs.Seek(0, SeekOrigin.End); // 追加位对齐文件尾（头校验读取后流位置在头尾之间）
        }
    }

    /// <summary>读头 32 字节校验 magic 与 videoId（重开不盲信旧文件）。</summary>
    private bool HeaderMatches(long videoId)
    {
        try
        {
            _fs.Seek(0, SeekOrigin.Begin);
            Span<byte> header = stackalloc byte[HeaderSize];
            var read = 0;
            while (read < HeaderSize)
            {
                var n = _fs.Read(header[read..]);
                if (n <= 0) return false;
                read += n;
            }
            if (!header[..Magic.Length].SequenceEqual(Magic)) return false;
            return BinaryPrimitives.ReadInt64LittleEndian(header[8..]) == videoId;
        }
        catch (Exception ex)
        {
            PlatformLog.W($"侧车头读取失败按不符处理: {ex.Message}");
            return false;
        }
    }

    public (long Offset, long Length) Append(long videoId, long frameNo, ReadOnlyMemory<byte> payload)
    {
        lock (_lock)
        {
            var recordLen = 8 + 1 + 4 + 16 + payload.Length;
            var buf = new byte[recordLen];
            BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(0, 8), frameNo);
            buf[8] = 0; // 档位由索引承载，侧车记录留档位字节位
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(9, 4), payload.Length);
            var hash = SHA256.HashData(payload.Span)[..16];
            hash.CopyTo(buf.AsSpan(13, 16));
            payload.Span.CopyTo(buf.AsSpan(29));

            var offset = _cursor;
            _fs.Write(buf);
            _fs.Flush(); // 帧级持久化：写完即落
            _cursor += recordLen;
            return (offset, recordLen);
        }
    }

    public void Dispose()
    {
        lock (_lock) { _fs.Dispose(); }
    }
}

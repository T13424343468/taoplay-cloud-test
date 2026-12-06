using Android.Media;

namespace TaoPlay.Platform.Android;

/// <summary>
/// MediaCodec 硬编封装（设计书：增强帧编码硬编优先、软编兜底）。
/// 输入增强帧负载，输出编码帧；编码器不可用或失败时上层切软编（FFmpeg）。
/// </summary>
public sealed class MediaCodecEncodeStation : IDisposable
{
    private MediaCodec? _codec;
    private bool _started;

    public int Width { get; private set; }
    public int Height { get; private set; }

    /// <summary>累计静默丢帧数（输入缓冲忙/无输出均计），可观测口径（编码规范五.5）。</summary>
    public long DroppedFrames { get; private set; }

    /// <summary>尝试按尺寸创建硬编码器（H.264 基线，后续按档位扩 HEVC）。</summary>
    public bool TryOpen(int width, int height, int fps = 30, int bitrateBps = 4_000_000)
    {
        Width = width; Height = height;
        string? name = null;
        foreach (var info in new MediaCodecList(MediaCodecListKind.RegularCodecs).GetCodecInfos() ?? Array.Empty<MediaCodecInfo>())
        {
            if (info.IsEncoder && info.GetSupportedTypes().Contains("video/avc", StringComparer.OrdinalIgnoreCase))
            {
                name = info.Name;
                break;
            }
        }
        if (name is null) return false; // 无硬编，上层切软编

        var format = new MediaFormat();
        format.SetString(MediaFormat.KeyMime, "video/avc");
        format.SetInteger(MediaFormat.KeyWidth, width);
        format.SetInteger(MediaFormat.KeyHeight, height);
        format.SetInteger(MediaFormat.KeyBitRate, bitrateBps);
        format.SetInteger(MediaFormat.KeyFrameRate, fps);
        format.SetInteger(MediaFormat.KeyIFrameInterval, 5);

        _codec = MediaCodec.CreateByCodecName(name);
        _codec.Configure(format, null, null, MediaCodecConfigFlags.None);
        _codec.Start();
        _started = true;
        return true;
    }

    /// <summary>提交一帧负载并取编码输出；无输出返回 null。</summary>
    public byte[]? EncodeFrame(ReadOnlyMemory<byte> framePayload, long ptsUs, int timeoutUs = 10000)
    {
        if (!_started || _codec is null) return null;

        var inId = _codec.DequeueInputBuffer(timeoutUs);
        if (inId < 0)
        {
            // 输入缓冲忙：本帧进不去编码器，计数并落日志（低频事件，不拖节奏）。
            DroppedFrames++;
            PlatformLog.W($"编码器输入缓冲忙，丢帧 #{DroppedFrames} (pts={ptsUs})");
            return null;
        }
        {
            var inBuf = _codec.GetInputBuffer(inId)!;
            if (framePayload.Length > inBuf.Capacity())
            {
                // 负载超输入缓冲：整帧真丢（截断拷入=花屏），空缓冲回队防输入缓冲泄漏饿死编码器。
                DroppedFrames++;
                PlatformLog.W($"编码帧负载 {framePayload.Length} 超输入缓冲 {inBuf.Capacity()}，整帧丢弃 #{DroppedFrames}");
                _codec.QueueInputBuffer(inId, 0, 0, ptsUs, MediaCodecBufferFlags.None);
                return null;
            }
            var n = framePayload.Length;
            var tmp = new byte[n];
            framePayload.Span[..n].CopyTo(tmp);
            inBuf.Position(0);
            inBuf.Put(tmp, 0, n);
            _codec.QueueInputBuffer(inId, 0, n, ptsUs, MediaCodecBufferFlags.None);
        }

        var info = new MediaCodec.BufferInfo();
        var outId = _codec.DequeueOutputBuffer(info, timeoutUs);
        if (outId < 0) return null;
        byte[]? result = null;
        if ((info.Flags & MediaCodecBufferFlags.CodecConfig) == 0 && info.Size > 0)
        {
            var outBuf = _codec.GetOutputBuffer(outId)!;
            result = new byte[info.Size];
            outBuf.Position(info.Offset);
            outBuf.Get(result, 0, info.Size);
        }
        _codec.ReleaseOutputBuffer(outId, false);
        return result;
    }

    public void Dispose()
    {
        if (_started) { Safe.Run(() => _codec?.Stop(), "编码器停止"); }
        _codec?.Dispose();
        _started = false;
    }
}

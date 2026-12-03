namespace TaoPlay.Pipeline.Frames;

/// <summary>增强档位（对齐 TaoAura S/A/B/C/Off 口径）。</summary>
public enum FrameGrade
{
    /// <summary>原样（未增强或增强关档）。</summary>
    Off = 0,
    S = 1,
    A = 2,
    B = 3,
    C = 4,
}

/// <summary>单帧在侧车索引中的状态。</summary>
public enum FrameState
{
    /// <summary>无增强记录：读原片。</summary>
    Original = 0,

    /// <summary>有增强记录：读侧车（含 Off 档按原样落盘并如实标注的帧）。</summary>
    Written = 1,
}

/// <summary>
/// 管线内流转的视频帧。帧号全局唯一（按片源时间轴），落盘按帧号寻址，与观看顺序无关。
/// 像素载体由平台层持有（指针或缓冲），本层只带元数据与负载引用。
/// </summary>
public sealed class VideoFrame
{
    public VideoFrame(long frameNo, long ptsUs, int width, int height, FrameGrade grade, ReadOnlyMemory<byte> payload)
    {
        FrameNo = frameNo;
        PtsUs = ptsUs;
        Width = width;
        Height = height;
        Grade = grade;
        Payload = payload;
    }

    /// <summary>全局帧号（片源内唯一、单调）。</summary>
    public long FrameNo { get; }

    /// <summary>显示时间戳（微秒）。</summary>
    public long PtsUs { get; }

    public int Width { get; }
    public int Height { get; }

    /// <summary>本帧当前档位（解码出帧为 Off，AI 站加工后升档）。</summary>
    public FrameGrade Grade { get; set; }

    /// <summary>帧负载（增强后为增强帧；Off 档按原样落盘）。</summary>
    public ReadOnlyMemory<byte> Payload { get; set; }
}

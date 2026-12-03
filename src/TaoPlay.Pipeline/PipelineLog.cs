using System;

namespace TaoPlay.Pipeline;

/// <summary>管线层日志出口（宿主注入；空=静默）。落盘站/引擎收尾异常经此可观测。</summary>
public static class PipelineLog
{
    public static Action<string>? Sink { get; set; }

    public static void W(string msg) => Sink?.Invoke(msg);
}

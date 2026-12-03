using System;

namespace TaoAura.Video;

/// <summary>统一安全包装（编码规范五.5 空吞收敛）：清理/收尾路径异常不外抛，落引擎日志后继续。</summary>
internal static class Safe
{
    public static void Run(Action action, string what)
    {
        try { action(); }
        catch (Exception ex) { AuraLog.Info($"[safe] {what}: {ex.Message}"); }
    }
}

using System;

namespace TaoPlay.Phone
{
    /// <summary>统一安全包装（编码规范五.5 空吞收敛）：清理路径异常不外抛，落应用日志后继续。</summary>
    internal static class Safe
    {
        public static void Run(Action action, string what)
        {
            try { action(); }
            catch (Exception ex) { AppLog.W($"[safe] {what}: {ex.Message}"); }
        }
    }
}

namespace TaoPlay.Platform;

/// <summary>
/// 平台层日志出口：底层组件（解码/编码/音频站）经此记录，不反向依赖壳层。
/// 宿主启动时把 Sink 指到应用日志（AppLog），未挂 Sink 时只进系统 logcat。
/// </summary>
public static class PlatformLog
{
    /// <summary>宿主注入的落盘出口（可空；空=只进 logcat）。</summary>
    public static Action<string>? Sink { get; set; }

    public static void W(string msg)
    {
#if ANDROID
        try { global::Android.Util.Log.Warn("TaoPlay.Platform", msg); } catch { /* 日志器自身，静默豁免 */ }
#endif
        try { Sink?.Invoke(msg); } catch { /* 日志器自身，静默豁免 */ }
    }
}

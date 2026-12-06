using Android.App;
using Android.Util;
using Android.Views;
using TaoAura.Video;
using TaoPlay.Phone.Model;
using TaoPlay.Platform.Android;
using AuraEngine = TaoAura.Video.AuraVideoEngine;

namespace TaoPlay.Phone
{
    /// <summary>
    /// TaoAura 画质引擎装配（2026-12-06 引擎接入令，仿 AI 版 AuraWiring 裁剪）：
    /// 日志出口接 AppLog、屏幕账首装灌入、开关读偏好（默认关）、挂点工厂接解码站中性缝。
    /// 引擎关=工厂 null=解码直出视图面，与 v25.3 行为逐位一致（第一道验收=直通零差异）。
    /// </summary>
    internal static class AuraWiring
    {
        private static bool _wired;

        /// <summary>启动装配一次（OnCreate 调）：装配失败只落日志不挡启动。</summary>
        public static void Attach(Activity activity)
        {
            if (_wired) return;
            _wired = true;
            try
            {
                // 引擎日志出口 → 应用日志文件（诊断包口径, 不上屏不打扰）
                AuraLog.Sink = AppLog.W;

                // 屏幕账首装灌入（老板 2026-12-04 令「首装读设备能力的边直接用」）：
                // 长短边+刷新率实读灌入, 灌入即 DisplayProbed=true, 引擎不再重复读设备。
                // 取数口径与引擎 ProbeDisplay 兜底一致: API30+ 窗口真实度量, 低版本 GetRealMetrics
                int w = 0, h = 0;
                if (OperatingSystem.IsAndroidVersionAtLeast(30))
                {
                    var metrics = activity.WindowManager?.CurrentWindowMetrics;
                    if (metrics is { } wm) { w = wm.Bounds.Width(); h = wm.Bounds.Height(); }
                }
                else
                {
#pragma warning disable CA1422 // API 31+ 标弃但仍生效, 仅低版本分支可达, 与引擎 ProbeDisplay 同口径
                    var dm = new DisplayMetrics();
                    activity.WindowManager?.DefaultDisplay?.GetRealMetrics(dm);
#pragma warning restore CA1422
                    if (dm.WidthPixels > 0) { w = dm.WidthPixels; h = dm.HeightPixels; }
                }
                float refresh = activity.WindowManager?.DefaultDisplay?.RefreshRate ?? 0f;
                if (w > 0) AuraEngine.SetDisplayTarget(w, h, refresh);

                // 上岗证：引擎接入测试包走评估分支口径（AI 版 AuraWiring 同款）
                AuraVideoEngine.Certified = true;

                // 开关：偏好读一次, 同步引擎开关; 默认关=直出
                SyncEnabled();

                // 挂点工厂：开=接解码站中性缝（IAuraVideoSink→IEngineVideoSink 适配, 平台层零引擎依赖）; 关=null=直出
                WireSinkFactory();

                AppLog.W($"[Aura] 装配完成 开关={(AppSettings.Current.AuraEnabled ? "开" : "关")} 档位={AuraEngine.Current.Tier} 屏幕={AuraEngine.DisplayW}x{AuraEngine.DisplayH}@{AuraEngine.DisplayRefresh:F0}");
            }
            catch (Exception ex)
            {
                AppLog.W($"[Aura] 装配失败降级直出: {ex.GetType().Name} {ex.Message}");
            }
        }

        /// <summary>开关同步（偏好变更后调；挂点随会话开站创建, 切开关后下一次起播生效）。</summary>
        public static void SyncEnabled() => AuraEngine.Current.HdrEnabled = AppSettings.Current.AuraEnabled;

        private static void WireSinkFactory()
        {
            MediaCodecDecodeStation.VideoSinkFactory = AppSettings.Current.AuraEnabled
                ? target => AuraEngine.Current.CreateVideoSink(target) is { } sink
                    ? new EngineSinkAdapter(sink)
                    : null
                : null;
        }

        /// <summary>引擎挂点 → 平台层中性接口适配器（字段直通, 仿 AI 版 AuraSinkAdapter）。</summary>
        private sealed class EngineSinkAdapter : IEngineVideoSink
        {
            private readonly IAuraVideoSink _sink;
            public EngineSinkAdapter(IAuraVideoSink sink) => _sink = sink;
            public Surface InputSurface => _sink.InputSurface;
            public void SetOutputSurface(Surface? target) => _sink.SetOutputSurface(target);
            public bool IsFailed => _sink.IsFailed;
            public long HeartbeatAgeMs => _sink.HeartbeatAgeMs;
            public bool StageBusy => _sink.StageBusy;
            public void Dispose() => _sink.Dispose();
        }
    }
}

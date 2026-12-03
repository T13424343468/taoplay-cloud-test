using System;
using Android.App;
using Android.OS;
using Android.Views;

namespace TaoAura.Video;

/// <summary>
/// TaoAura 画质引擎总控（方案 02 图1 第四层·视频半边）：探测判档一次、独立开关、
/// 按档位创建视频挂点（HDR/画质增强）。不参与取流、不参与换台决策；
/// 创建失败一律降级直出，播放永不被引擎挡住。
/// </summary>
public sealed class AuraVideoEngine
{
    public static AuraVideoEngine Current { get; } = new();

    private AuraTier _tier = AuraTier.DirectOut;
    private AuraDeviceCapabilities _caps = default;

    /// <summary>AI 优化站（AI增强内置方案 12-03 拍板）：解码后先过 AI、再走音画质引擎收尾；
    /// 站内任何异常只跳过 AI 加工，帧照常走引擎管线——不允许直出，必须走引擎。</summary>
    public AuraAiEnhancer AiEnhancer { get; } = new();

    /// <summary>画质引擎独立开关（方案 09-M4：可独立开关；持久化由宿主偏好管）。默认关=直出（老板 2026-12-01 令：引擎稳定前不接用户画面）。</summary>
    public bool HdrEnabled { get; set; } = false;

    /// <summary>引擎上岗证（老板 2026-12-01 令：引擎测试做透做通、全测通过前不接用户画面）。
    /// 未认证=false：宿主偏好即使存了「开」也强制直出，防真机残留旧开关把病引擎接回画面。</summary>
    public static bool Certified { get; set; } = false;

    /// <summary>当前档位（诊断页读数用）。</summary>
    public AuraTier Tier => _tier;

    /// <summary>探测与判档（启动时一次，主线程；运行中不反复探测）。</summary>
    public void Initialize(Activity activity)
    {
        _caps = AuraDeviceProbe.Probe(activity);
        _tier = AuraTierPolicy.Decide(_caps);
        // AI 优化站判档（零微基准：只读系统信息；原生内核未装载前站保持关闭，帧直通引擎）
        string? soc = null;
        try { if (OperatingSystem.IsAndroidVersionAtLeast(31)) soc = Build.SocModel; } catch { soc = null; }
        long totalMem = 0; int cores = 0;
        try
        {
            var act = activity.ApplicationContext ?? activity;
            using var am = (ActivityManager)act.GetSystemService(global::Android.Content.Context.ActivityService)!;
            if (am != null)
            {
                var mem = new ActivityManager.MemoryInfo();
                am.GetMemoryInfo(mem);
                totalMem = mem.TotalMem;
            }
        }
        catch (Exception ex) { AuraLog.Info($"[Aura] 内存信息读取失败按 0 兜底: {ex.Message}"); }
        try { cores = Java.Lang.Runtime.GetRuntime()?.AvailableProcessors() ?? 0; }
        catch (Exception ex) { AuraLog.Info($"[Aura] 核数读取失败按 0 兜底: {ex.Message}"); }
        AiEnhancer.Initialize(
            socModel: soc,
            gpuRenderer: null, // GL 上下文建起后由管线回读 GL_RENDERER 复核（对齐 AuraDeviceProbe 口径）
            totalMemBytes: totalMem,
            cpuCores: cores,
            nativeKernel: null);
        AuraLog.Info($"[Aura] 判档={_tier}（HDR屏={_caps.HdrScreen} GPU高档={_caps.GpuHighTier} 硬解={_caps.DecodeCapable}）");
    }

    /// <summary>视频挂点工厂（宿主接给内核 VideoSinkFactory）。关闭/直出档/创建失败 → null=直出。</summary>
    public IAuraVideoSink? CreateVideoSink(Surface target)
    {
        if (!HdrEnabled || !AuraTierPolicy.IsEnhancing(_tier)) return null;
        try
        {
            return new AuraVideoPipeline(target, _tier, AiEnhancer);
        }
        catch (Exception ex)
        {
            AuraLog.Info($"[Aura] 视频挂点创建失败降级直出：{ex.Message}");
            return null;
        }
    }

    /// <summary>功耗看门狗（方案 07-1：超预算自动降级 局部→全局→旁路直出）。帧耗时超预算时调用。</summary>
    public void ReportOverBudget()
    {
        var next = AuraTierPolicy.Downgrade(_tier);
        if (next != _tier)
        {
            _tier = next;
            AuraLog.Info($"[Aura] 功耗超预算降级 → {_tier}");
        }
    }
}

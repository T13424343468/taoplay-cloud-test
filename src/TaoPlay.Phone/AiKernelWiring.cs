using System;
using System.IO;
using Android.Content;
using TaoAura.Video;
using TaoPlay.Phone.Model;

namespace TaoPlay.Phone;

/// <summary>
/// AI 原生内核装配（2026-12-04 令，对齐 TaoLive AI 版 AuraWiring 口径）：
/// 模型资产随包落位 FilesDir → 装载 libtaoai → JNI 包装注入 AI 站。
/// 任何异常只关 AI 站（帧直通引擎），播放永不被挡。
/// </summary>
internal static class AiKernelWiring
{
    /// <summary>启动装配（OnCreate 调用一次）：引擎判档后装载原生内核，装载成功 AI 站才真正开。</summary>
    public static void Attach(Context context)
    {
        try
        {
            // AI 评估口径（老板 2026-12-04 令「所有开关默认开」）：上岗证放行，开关读设置（默认 3=开）
            AuraVideoEngine.Certified = true;
            var engine = AuraVideoEngine.Current;
            engine.HdrEnabled = AppSettings.Current.AiEnhanceTier > 0 && AuraVideoEngine.Certified;

            var assetDir = Path.Combine(context.FilesDir?.AbsolutePath ?? ".", "taoai_models");
            if (!TryExtractModelAssets(context, assetDir))
            {
                AppLog.W("[Aura] AI 模型资产落位失败，AI 站关，帧直通引擎");
                engine.AiEnhancer.OnModelAssetsReady(false);
                return;
            }
            Java.Lang.JavaSystem.LoadLibrary("taoai"); // libtaoai.so 随包（缺=AI 关，播放不受影响）
            var kernel = new TaoAiKernelJni(); // 所有权移交 AI 站（站释放时统一 Dispose）
            if (!kernel.Init(assetDir))
            {
                AppLog.W("[Aura] AI 内核初始化失败，AI 站关，帧直通引擎");
                engine.AiEnhancer.OnModelAssetsReady(false);
                return;
            }
            // 经公开接缝注入（引擎 Initialize 先以 null 判档，宿主装载成功后重判开站）
            string? soc = null;
            try { if (OperatingSystem.IsAndroidVersionAtLeast(31)) soc = Android.OS.Build.SocModel; } catch { soc = null; }
            engine.AiEnhancer.Initialize(socModel: soc, gpuRenderer: null, totalMemBytes: 0, cpuCores: 0, nativeKernel: kernel);
            engine.AiEnhancer.OnModelAssetsReady(true);
            AppLog.W("[Aura] AI 原生内核装载完成，AI 站开");
        }
        catch (Exception ex)
        {
            AppLog.W($"[Aura] AI 原生内核未装载（AI 站关，帧直通引擎）：{ex.GetType().Name} {ex.Message}");
        }
    }

    /// <summary>模型资产落位（随包口径）：Assets/taoai_models 清单逐个落到 FilesDir/taoai_models，
    /// 已在位且字节数一致者跳过（升级换模型按大小差异自动覆盖）。任何异常=false，AI 站关。</summary>
    private static bool TryExtractModelAssets(Context context, string assetDir)
    {
        try
        {
            string[] files =
            [
                "realesr-animevideov3-x4-int8.param", "realesr-animevideov3-x4-int8.bin",
                "realesr-animevideov3-x4.param", "realesr-animevideov3-x4.bin",
                "flownet.param", "flownet.bin",
            ];
            Directory.CreateDirectory(assetDir);
            using var assets = context.Assets;
            if (assets == null) return false;
            foreach (var name in files)
            {
                var target = Path.Combine(assetDir, name);
                using var src = assets.Open($"taoai_models/{name}");
                long expected = src.Length;
                if (File.Exists(target) && new FileInfo(target).Length == expected) continue;
                using var dst = File.Create(target);
                src.CopyTo(dst);
            }
            return true;
        }
        catch (Exception ex)
        {
            AppLog.W($"[Aura] 模型资产落位异常：{ex.Message}");
            return false;
        }
    }
}

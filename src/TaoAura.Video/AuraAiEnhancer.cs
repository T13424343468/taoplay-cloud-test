using System;
using System.Threading;

namespace TaoAura.Video;

/// <summary>
/// AI 优化站（AI增强内置方案，老板 2026-12-03 拍板）：解码后的帧先过本站、再走音画质引擎收尾。
/// 铁律：不允许直出，必须走引擎——本站任何异常只跳过 AI 加工，帧照常流向引擎管线，绝不绕过引擎、绝不吞帧。
/// 模型资产约 12MB 按需下载，不拖累引擎包；下载失败=AI 关，播放照常。
/// </summary>
public sealed class AuraAiEnhancer : IDisposable
{
    /// <summary>原生内核接缝（libtaoai 落地后由 JNI 实现注入；沙箱/未装载=null=站关，帧直通引擎）。</summary>
    public interface INativeAiKernel
    {
        /// <summary>处理一帧；返回 false=本帧放弃 AI（帧仍交引擎，不吞）。</summary>
        bool ProcessFrame(IntPtr frameBuf, int frameBytes, int srcW, int srcH, IntPtr outBuf, int outBytes, out int outW, out int outH);

        /// <summary>切换运行口径（升降档时调用；切档失败返回 false=保持原口径）。</summary>
        bool ApplyLevel(AuraAiGovernor.RunLevel level);

        void Dispose();
    }

    private AuraAiTier _tier = AuraAiTier.C;
    private AuraAiGovernor? _governor;
    private INativeAiKernel? _kernel;
    private volatile bool _stationOff = true;   // 站关旗：true=跳过 AI 加工（帧直通引擎）
    private long _budgetMs = 33;                // 30fps 基准；插帧档由引擎喂实际口径
    private readonly object _lock = new();

    /// <summary>初始档（启动判档结果，诊断读数）。</summary>
    public AuraAiTier Tier => _tier;

    /// <summary>站是否在加工（false=跳过 AI，帧直通引擎——不允许直出，只是不过 AI 这一站）。</summary>
    public bool Active => !_stationOff && _kernel is not null;

    /// <summary>
    /// 启动判档（主线程一次）：只读系统信息，毫秒级零负载；三层识别落初始档。
    /// nativeKernel 为 null（内核未装载）时站保持关闭，不影响引擎其余部分。
    /// </summary>
    public void Initialize(string? socModel, string? gpuRenderer, long totalMemBytes, int cpuCores, INativeAiKernel? nativeKernel)
    {
        lock (_lock)
        {
            _tier = AuraAiTierPolicy.Decide(socModel, gpuRenderer, totalMemBytes, cpuCores);
            _kernel = nativeKernel;
            if (_tier == AuraAiTier.C || nativeKernel is null)
            {
                _stationOff = true; // C 档或内核未装载：站关，帧直通引擎
                AuraLog.Sink?.Invoke($"[AuraAI] 判档={_tier} 站关（{(nativeKernel is null ? "内核未装载" : "AI 全关")}），帧直通引擎");
                return;
            }
            _stationOff = false;
            _governor = new AuraAiGovernor(_budgetMs);
            AuraLog.Sink?.Invoke($"[AuraAI] 判档={_tier} 站开（初始口径=Full），模型资产按需下载");
        }
    }

    /// <summary>喂一帧：站开且内核在位才加工；任何异常只关站不吞帧——返回 false=本帧未加工，帧照常交引擎。</summary>
    public bool TryProcessFrame(IntPtr frameBuf, int frameBytes, int srcW, int srcH, IntPtr outBuf, int outBytes, out int outW, out int outH)
    {
        outW = srcW; outH = srcH;
        if (_stationOff || _kernel is null || _governor is null) return false;

        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            if (!_kernel.ProcessFrame(frameBuf, frameBytes, srcW, srcH, outBuf, outBytes, out var w, out var h))
            {
                // 内核主动放弃本帧（如首帧预热）：不吞帧，也不计超时账
                return false;
            }
            outW = w; outH = h;
            sw.Stop();
            var changed = _governor.RecordFrame(sw.Elapsed.TotalMilliseconds);
            if (changed) ApplyLevel(_governor.Level);
            return true;
        }
        catch (Exception ex)
        {
            // 红线：AI 挂了跳过这一站，帧照常走引擎管线（不允许直出≠不许跳过 AI，是不许绕过引擎）
            _stationOff = true;
            AuraLog.Sink?.Invoke($"[AuraAI] 加工异常关站（帧直通引擎）：{ex.Message}");
            return false;
        }
    }

    private void ApplyLevel(AuraAiGovernor.RunLevel level)
    {
        try
        {
            if (_kernel is not null && _kernel.ApplyLevel(level))
            {
                _stationOff = level != AuraAiGovernor.RunLevel.Off;
                AuraLog.Sink?.Invoke($"[AuraAI] 运行口径 → {level}{(level == AuraAiGovernor.RunLevel.Off ? "（站关，帧直通引擎）" : "")}");
            }
        }
        catch (Exception ex)
        {
            _stationOff = true;
            AuraLog.Sink?.Invoke($"[AuraAI] 切档异常关站（帧直通引擎）：{ex.Message}");
        }
    }

    /// <summary>模型资产就位通知（下载完成后由宿主调；失败也照调——站保持关闭，播放不受影响）。</summary>
    public void OnModelAssetsReady(bool ok)
    {
        lock (_lock)
        {
            if (!ok)
            {
                _stationOff = true;
                AuraLog.Sink?.Invoke("[AuraAI] 模型资产不可用，站关（帧直通引擎，播放不受影响）");
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _stationOff = true;
            Safe.Run(() => _kernel?.Dispose(), "AI 内核释放");
            _kernel = null;
            _governor = null;
        }
    }
}

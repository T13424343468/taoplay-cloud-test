using Android.Views;

namespace TaoPlay.Platform.Android;

/// <summary>
/// 视频挂点中性接口（引擎接入 2026-12-06，契约「宿主除接口外零改动」）：
/// 解码站只认本口不摸引擎实现（依赖倒置，仿 ExoPlayerKernel IEngineVideoSink 口径）。
/// 工厂返回 null=直出现状；实现方失败降级由工厂侧负责，解码站永不被挂点挡住。
/// </summary>
public interface IEngineVideoSink : IDisposable
{
    /// <summary>解码器应配置到的输入面（实现方自建中间面；解码站把它当输出面配给解码器）。</summary>
    Surface InputSurface { get; }

    /// <summary>热态换面：输出目标面变化（挂真面/摘面）。null=暂停输出（保留最后帧，不崩不抛）。</summary>
    void SetOutputSurface(Surface? target);

    /// <summary>渲染线程是否已失活：解码站/宿主据此摘挂点回直出，不再向死引擎出帧。</summary>
    bool IsFailed { get; }

    /// <summary>渲染线程心跳年龄毫秒：线程挂起（未抛异常）即持续增长，探针判据扩为 IsFailed||心跳超时。</summary>
    long HeartbeatAgeMs { get; }

    /// <summary>加工站在班旗：真=渲染线程正跑重加工（忙非死），探针据此放宽心跳判据。</summary>
    bool StageBusy { get; }
}

using TaoAura.Video;
using Xunit;

namespace TaoPlay.Tests;

/// <summary>
/// 引擎接入直通零差异锚定（2026-12-06 引擎接入令，契约「第一道验收先锁直通零差异」）：
/// 引擎侧判据锚定——默认能力账/直出档/降级终态一律落直出，宿主解码直出路径与 v25.3 逐位一致。
/// （CreateVideoSink 判据 = !HdrEnabled || !IsEnhancing(tier) → null=直出；本组断言锁死判据的引擎半边，
///   宿主半边「工厂 null=解码直出视图面」由解码站缝的原样直出路径保证，真机验收复核。）
/// </summary>
public class AuraDirectOutAnchorTests
{
    [Fact]
    public void 探测未完成_判档直出()
    {
        // 默认能力账 (探测未跑): 判档必直出 ⇒ 引擎开也不建挂点 ⇒ 解码直出, 与引擎关逐位一致
        var tier = AuraTierPolicy.Decide(new AuraDeviceCapabilities(
            HdrScreen: false, GpuHighTier: false, DecodeCapable: false, ProbeCompleted: false));
        Assert.Equal(AuraTier.DirectOut, tier);
    }

    [Fact]
    public void 直出档_零计算_挂点工厂必返空()
    {
        // IsEnhancing(DirectOut)=false ⇒ CreateVideoSink 判据命中 ⇒ 返 null=直出 (直出档零计算契约)
        Assert.False(AuraTierPolicy.IsEnhancing(AuraTier.DirectOut));
    }

    [Fact]
    public void 功耗降级阶梯_终态直出_直出原地不动()
    {
        // 降级阶梯逐档走到底=直出; 直出再降仍直出 (失败降级直出契约, 播放永不被引擎挡住)
        var tier = AuraTier.HdrFull;
        for (int i = 0; i < 5; i++) tier = AuraTierPolicy.Downgrade(tier);
        Assert.Equal(AuraTier.DirectOut, tier);
    }

    [Fact]
    public void 引擎日志出口_公共可装配()
    {
        // 装配口锚定: Sink 公共可写 (宿主注入日志出口的接缝在), 默认 null=静默
        var sink = AuraLog.Sink;
        try
        {
            Action<string> probe = _ => { };
            AuraLog.Sink = probe;
            Assert.Equal(probe, AuraLog.Sink);
        }
        finally
        {
            AuraLog.Sink = sink;
        }
    }
}

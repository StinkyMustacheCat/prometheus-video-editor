using Prometheus.Client.Services;

namespace Prometheus.UnitTests;

public class ApuOptimizationProfileTests
{
    private static ProcessingAdapter Adapter(uint vendor, bool uma, long luid = 1) =>
        new(0, "QA", luid, "QA", vendor, 0, "QA", false, uma, 0, 0, 0, 0, true);

    private static ProcessingHardwareSnapshot Hardware(params ProcessingAdapter[] adapters) =>
        new("QA", 8, 8UL << 30, 7UL << 30, 4UL << 30, "Windows", adapters, 1, null);

    [Fact]
    public void EnablesOnlyEligibleSingleAmdUmaAdapter()
    {
        var amd = Adapter(0x1002, true);
        Assert.True(ApuOptimizationProfile.IsEligible(Hardware(amd)));
        Assert.False(ApuOptimizationProfile.IsEligible(Hardware(Adapter(0x10de, false))));
        Assert.False(ApuOptimizationProfile.IsEligible(Hardware(Adapter(0x1002, false))));
        Assert.False(ApuOptimizationProfile.IsEligible(Hardware(amd, Adapter(0x10de, false, 2))));
        Assert.False(ApuOptimizationProfile.IsEligible(Hardware(amd) with { UsableRamBytes = 32UL << 30 }));
        Assert.False(ApuOptimizationProfile.IsEligible(Hardware(amd) with { Error = "QA" }));
        Assert.False(ApuOptimizationProfile.IsEligible(Hardware(amd) with { CompositionLuid = null }));
    }
}

using Prometheus.Client.Services;

namespace Prometheus.UnitTests;

public class HardwareOptimizationProfileTests
{
    private static ProcessingAdapter Adapter(uint vendor, bool uma, long luid = 1) =>
        new(0, "QA", luid, "QA", vendor, 0, "QA", false, uma, 0, 0, 0, 0, true);

    private static ProcessingHardwareSnapshot Hardware(params ProcessingAdapter[] adapters) =>
        new("QA", 8, 8UL << 30, 7UL << 30, 4UL << 30, "Windows", adapters, 1, null);

    [Fact]
    public void EnablesOnlyEligibleSingleAmdUmaAdapter()
    {
        var amd = Adapter(0x1002, true);
        Assert.True(HardwareOptimizationProfile.IsApuEligible(Hardware(amd)));
        Assert.False(HardwareOptimizationProfile.IsApuEligible(Hardware(Adapter(0x10de, false))));
        Assert.False(HardwareOptimizationProfile.IsApuEligible(Hardware(Adapter(0x1002, false))));
        Assert.False(HardwareOptimizationProfile.IsApuEligible(Hardware(amd, Adapter(0x10de, false, 2))));
        Assert.False(HardwareOptimizationProfile.IsApuEligible(Hardware(amd) with { UsableRamBytes = 32UL << 30 }));
        Assert.False(HardwareOptimizationProfile.IsApuEligible(Hardware(amd) with { Error = "QA" }));
        Assert.False(HardwareOptimizationProfile.IsApuEligible(Hardware(amd) with { CompositionLuid = null }));
    }

    [Fact]
    public void EnablesNvidiaProfileOnlyOnSufficientDedicatedHardware()
    {
        var nvidia = Adapter(0x10de, false) with { DedicatedBytes = 12UL << 30 };
        var software = Adapter(0x1414, false, 2) with { Software = true, D3D11 = false };
        var hardware = Hardware(nvidia, software) with { UsableRamBytes = 32UL << 30, LogicalProcessors = 24 };
        Assert.True(HardwareOptimizationProfile.IsNvidiaEligible(hardware));
        Assert.False(HardwareOptimizationProfile.IsApuEligible(hardware));
        Assert.False(HardwareOptimizationProfile.IsNvidiaEligible(hardware with { UsableRamBytes = 8UL << 30 }));
        Assert.False(HardwareOptimizationProfile.IsNvidiaEligible(hardware with { LogicalProcessors = 4 }));
        Assert.False(HardwareOptimizationProfile.IsNvidiaEligible(hardware with { Adapters = [nvidia with { DedicatedBytes = 4UL << 30 }] }));
        Assert.False(HardwareOptimizationProfile.IsNvidiaEligible(hardware with { Adapters = [nvidia with { UnifiedMemory = null }] }));
        Assert.False(HardwareOptimizationProfile.IsNvidiaEligible(hardware with { Adapters = [nvidia with { D3D11 = false }] }));
        Assert.False(HardwareOptimizationProfile.IsNvidiaEligible(hardware with { Adapters = [nvidia, Adapter(0x1002, true, 2)] }));
        Assert.False(HardwareOptimizationProfile.IsNvidiaEligible(hardware with { Error = "QA" }));
        Assert.False(HardwareOptimizationProfile.IsNvidiaEligible(hardware with { CompositionLuid = null }));
    }
}

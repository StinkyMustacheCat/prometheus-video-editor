using Prometheus.Client.Services;

namespace Prometheus.UnitTests;

public class PreviewCacheBudgetTests
{
    [Fact]
    public void PreservesMemoryHeadroomAndCapsRetentionOnLargeMachines()
    {
        const long mib = PreviewCacheBudget.MiB;
        Assert.Equal(0, PreviewCacheBudget.Limit(8UL << 30, 512UL << 20));
        Assert.Equal(64 * mib, PreviewCacheBudget.Limit(8UL << 30, 768UL << 20));
        Assert.Equal(128 * mib, PreviewCacheBudget.Limit(8UL << 30, 2UL << 30));
        Assert.Equal(256 * mib, PreviewCacheBudget.Limit(64UL << 30, 10UL << 30));
        Assert.Equal(32 * mib, PreviewCacheBudget.Limit(0, 0));
    }

    [Fact]
    public void EstimationCountsTheNativeDecoderAndBothSoftwareBuffers()
    {
        Assert.Equal(132_710_400, PreviewCacheBudget.VideoBytes(3840, 2160, 3840, 2160, software: true));
        Assert.Equal(67_276_800, PreviewCacheBudget.VideoBytes(640, 360, 3840, 2160, software: false));
        Assert.Equal(3_686_400, PreviewCacheBudget.VideoBytes(640, 360, 640, 360, software: true));
    }

    [Fact]
    public void PreflightAccountsForOriginalNativeDecodeAndScaledPresentation()
    {
        Assert.Equal(PreviewCacheBudget.VideoBytes(640, 360, 3840, 2160, false),
            PreviewCacheBudget.EstimateReader(3840, 2160, 640, false));
        Assert.Equal(PreviewCacheBudget.VideoBytes(720, 1280, 720, 1280, false),
            PreviewCacheBudget.EstimateReader(720, 1280, 0, false));
        Assert.Equal(PreviewCacheBudget.MgtBytes(640, 360),
            PreviewCacheBudget.EstimateReader(1920, 1080, 640, true));
    }
}

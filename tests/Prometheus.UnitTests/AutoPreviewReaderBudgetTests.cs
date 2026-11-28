using Prometheus.Client.Services;
using Prometheus.Core.Model;
using Prometheus.Core.Primitives;

namespace Prometheus.UnitTests;

public class AutoPreviewReaderBudgetTests
{
    [Theory]
    [InlineData("large.mov", "prores", "yuva444p12le", 3840, 2160, 1280)]
    [InlineData("large.MOV", "qtrle", "argb", 3840, 2160, 1280)]
    [InlineData("hd.mov", "qtrle", "argb", 1920, 1080, 0)]
    [InlineData("large.mov", "prores", "yuv422p10le", 3840, 2160, 0)]
    [InlineData("large.mov", "h264", "yuv420p", 3840, 2160, 0)]
    [InlineData("large.mkv", "prores", "yuva444p12le", 3840, 2160, 0)]
    [InlineData("old.mov", "prores", null, 3840, 2160, 0)]
    public void ColdStartLimitsOnlyKnownHighTrafficMovAlpha(string path, string codec, string? format,
        int width, int height, int expected)
    {
        var stream = new StreamInfo { Codec = codec, PixelFormat = format, Width = width, Height = height,
            NominalFps = new Rational(30, 1) };
        Assert.Equal(expected, AutoPreviewReaderBudget.InitialEdge(path, stream, 1280));
    }

    [Fact]
    public void HighTrafficMovCanStartAtMediumInASmallMonitor()
    {
        var stream = new StreamInfo { Codec = "prores", PixelFormat = "yuva444p12le", Width = 3840, Height = 2160,
            NominalFps = new Rational(30, 1) };
        Assert.Equal(640, AutoPreviewReaderBudget.InitialEdge("large.mov", stream, 640));
    }

    [Fact]
    public void LateReaderAdaptsWithoutChangingTheIndependentCompositor()
    {
        var reader = new AutoPreviewReaderBudget(0);
        var compositor = new DynamicPreviewBudget();
        foreach (var now in new[] { 0, 200, 400 })
        {
            var at = TimeSpan.FromMilliseconds(now);
            reader.Observe(at, TimeSpan.FromMilliseconds(160), 30, 3840);
            compositor.Observe(at, TimeSpan.FromMilliseconds(4), TimeSpan.FromMilliseconds(4), 60);
        }
        Assert.Equal(640, reader.Edge);
        Assert.Equal(0, compositor.Level);
    }

    [Fact]
    public void AGapOrSeekDiscardsEvidenceAndKeepsTheSelectedEdge()
    {
        var budget = new AutoPreviewReaderBudget(1280);
        Feed(budget, 0, 200, 90);
        Feed(budget, 1500, 1700, 90);
        Assert.Equal(1280, budget.Edge);
        budget.ResetEvidence();
        Feed(budget, 1720, 1920, 90);
        Assert.Equal(1280, budget.Edge);
        Feed(budget, 1940, 2120, 90);
        Assert.Equal(640, budget.Edge);
    }

    [Fact]
    public void RecoversStepwiseOnlyWithSustainedEstimatedHeadroom()
    {
        var budget = new AutoPreviewReaderBudget(640);
        Feed(budget, 0, 4000, 9);
        Assert.Equal(640, budget.Edge);
        Feed(budget, 4020, 7000, 1);
        Assert.Equal(640, budget.Edge);
        Feed(budget, 7020, 7040, 1);
        Assert.Equal(1280, budget.Edge);
        Feed(budget, 7060, 10080, 1);
        Assert.Equal(0, budget.Edge);
    }

    private static void Feed(AutoPreviewReaderBudget budget, int start, int end, int work)
    {
        for (var now = start; now <= end; now += 20)
            budget.Observe(TimeSpan.FromMilliseconds(now), TimeSpan.FromMilliseconds(work), 30, 3840);
    }
}

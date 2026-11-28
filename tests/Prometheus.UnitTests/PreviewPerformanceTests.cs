using Prometheus.Client.Services;
using Xunit.Abstractions;

namespace Prometheus.UnitTests;

public sealed class PreviewPerformanceTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(7, 5, 3, 24, PreviewUserSettings.AutoQualityIndex, 2)]
    [InlineData(10, 5, 3, 24, PreviewUserSettings.AutoQualityIndex, 1)]
    [InlineData(20, 16, 3, 24, 1, 1)]
    [InlineData(20, 18, 10, 24, 0, 1)]
    [InlineData(20, 18, 17, 24, 1, 0)]
    [InlineData(7, 15, 10, 12, 1, 1)]
    [InlineData(50, 45, 40, 24, -1, -1)]
    public void RecommendsQualityAndRefreshWithHeadroom(double full, double medium, double low,
        int fullFrames, int quality, int refresh)
    {
        var recommendation = PreviewPerformanceTest.Recommend([
            new(1920, 1080, fullFrames, full), new(640, 360, 24, medium), new(320, 180, 24, low)
        ]);
        if (quality < 0) Assert.Null(recommendation);
        else Assert.Equal(new PreviewPerformanceRecommendation(quality, refresh), recommendation);
    }

    [Fact]
    public void CancellationBeforeStartSkipsGpuWork()
    {
        Assert.Throws<OperationCanceledException>(() =>
            PreviewPerformanceTest.Run(null, null, new CancellationToken(true)));
    }

    [Fact]
    public void MeasuresCompletionsAcrossTheThreeSizes()
    {
        if (!OperatingSystem.IsWindows()) return;
        var result = PreviewPerformanceTest.Run(null, null, CancellationToken.None);
        Assert.False(string.IsNullOrWhiteSpace(result.Adapter));
        Assert.Equal(new[] { 1920, 640, 320 }, result.Samples.Select(sample => sample.Width));
        foreach (var sample in result.Samples)
        {
            Assert.InRange(sample.Frames, 1, 24);
            Assert.True(double.IsFinite(sample.P95Milliseconds) && sample.P95Milliseconds > 0);
            output.WriteLine($"{sample.Width}×{sample.Height}: {sample.P95Milliseconds:0.00} ms p95 ({sample.Frames} frames)");
        }
        output.WriteLine($"{result.Adapter}: {result.Recommendation?.Label ?? "Sin recomendación"}");
    }
}

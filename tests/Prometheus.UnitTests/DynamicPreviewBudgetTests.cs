using Prometheus.Client.Services;

namespace Prometheus.UnitTests;

public class DynamicPreviewBudgetTests
{
    [Fact]
    public void SustainedLoadLowersOneLevelAtATime()
    {
        var budget = new DynamicPreviewBudget();
        Feed(budget, 0, 420, 35);
        Assert.Equal(0, budget.OutputLongEdge(1920));

        Feed(budget, 440, 780, 35);
        Assert.Equal(1280, budget.OutputLongEdge(1920));

        Feed(budget, 800, 1260, 35);
        Assert.Equal(1, budget.Level);
        Feed(budget, 1280, 1540, 35);
        Assert.Equal(960, budget.OutputLongEdge(1920));
    }

    [Fact]
    public void RecoveryRequiresSustainedHeadroomAtEachLevel()
    {
        var budget = new DynamicPreviewBudget();
        Feed(budget, 0, 1400, 35);
        Assert.Equal(2, budget.Level);

        Feed(budget, 1420, 2800, 8);
        Assert.Equal(2, budget.Level);
        Feed(budget, 2820, 4500, 8);
        Assert.Equal(1, budget.Level);
        Feed(budget, 4520, 7800, 8);
        Assert.Equal(0, budget.Level);
    }

    [Fact]
    public void PausingResetsTheLevelAndASeekDiscardsOldPressure()
    {
        var budget = new DynamicPreviewBudget();
        Feed(budget, 0, 420, 35);
        budget.ResetEvidence();
        Feed(budget, 440, 1000, 35);
        Assert.Equal(0, budget.Level);

        Feed(budget, 1020, 1500, 35);
        Assert.Equal(1, budget.Level);
        budget.ResetEvidence();
        Assert.Equal(1, budget.Level);
        budget.Reset();
        Assert.Equal(0, budget.OutputLongEdge(1920));
    }

    [Fact]
    public void SlowSpikesAndSustainableWorkAtLowerFpsPreserveFullResolution()
    {
        var budget = new DynamicPreviewBudget();
        Feed(budget, 0, 3000, 24, fps: 30);
        budget.Observe(TimeSpan.FromMilliseconds(3020), TimeSpan.FromMilliseconds(240), TimeSpan.FromMilliseconds(12), 30);
        Feed(budget, 3040, 5000, 24, fps: 30);
        Assert.Equal(0, budget.Level);
    }

    [Fact]
    public void SlowSourceFramesWithCheapCompositionsPreserveDetail()
    {
        var budget = new DynamicPreviewBudget();
        Feed(budget, 0, 3000, 35, compositionMs: .8);
        Assert.Equal(0, budget.Level);
    }

    [Fact]
    public void AViewportAtTheMinimumDoesNotRescheduleTheCompositor()
    {
        var budget = new DynamicPreviewBudget();
        Feed(budget, 0, 1500, 35);
        Assert.Equal(2, budget.Level);
        for (var now = 1520; now <= 5000; now += 20)
            budget.Observe(TimeSpan.FromMilliseconds(now), TimeSpan.FromMilliseconds(35),
                TimeSpan.FromMilliseconds(35), 60, maximumLevel: 0);
        Assert.Equal(0, budget.Level);
    }


    [Fact]
    public void PlaybackUsesVisiblePixelsWithoutUpscalingSmallMontages()
    {
        var budget = new DynamicPreviewBudget();
        Assert.Equal(960, budget.PlaybackEdge(3840, 960, DynamicPreviewBudget.DynamicMinimumEdge));
        Assert.Equal(256, budget.PlaybackEdge(256, 960, DynamicPreviewBudget.DynamicMinimumEdge));
        Assert.Equal(0, DynamicPreviewBudget.MaximumLevel(256, DynamicPreviewBudget.DynamicMinimumEdge));

        Feed(budget, 0, 1540, 35);
        Assert.Equal(480, budget.PlaybackEdge(3840, 960, DynamicPreviewBudget.DynamicMinimumEdge));
        Assert.Equal(320, budget.PlaybackEdge(1920, 400, DynamicPreviewBudget.DynamicMinimumEdge));
        Assert.Equal(1, DynamicPreviewBudget.MaximumLevel(400, DynamicPreviewBudget.DynamicMinimumEdge));
        Assert.Equal(640, budget.PlaybackEdge(3840, 960, DynamicPreviewBudget.AutomaticMinimumEdge));
    }

    [Fact]
    public void RepeatedFramesAndSurfaceAllocationDoNotCountAsSustainedLoad()
    {
        var budget = new DynamicPreviewBudget();
        for (var ms = 0; ms <= 800; ms += 20)
            Sample(7, ms, rebuilt: false);
        Assert.Equal(0, budget.Level);

        for (var ms = 820; ms <= 1400; ms += 20)
            Sample(ms / 20, ms, rebuilt: false);
        Sample(71, 1420, rebuilt: true);
        Sample(71, 1440, rebuilt: false);
        Assert.Equal(0, budget.Level);
        for (var ms = 1460; ms <= 2140; ms += 20)
            Sample(ms / 20, ms, rebuilt: false);
        Assert.Equal(1, budget.Level);

        void Sample(long frame, int ms, bool rebuilt) => budget.ObserveFrame(frame, rebuilt,
            TimeSpan.FromMilliseconds(ms), TimeSpan.FromMilliseconds(35), TimeSpan.FromMilliseconds(10),
            targetFps: 60, maximumLevel: 2);
    }

    private static void Feed(DynamicPreviewBudget budget, int fromMs, int untilMs, int frameMs,
        double fps = 60, double? compositionMs = null)
    {
        var composition = TimeSpan.FromMilliseconds(compositionMs ?? frameMs * .25);
        for (var now = fromMs; now <= untilMs; now += 20)
            budget.Observe(TimeSpan.FromMilliseconds(now), TimeSpan.FromMilliseconds(frameMs), composition, fps);
    }
}

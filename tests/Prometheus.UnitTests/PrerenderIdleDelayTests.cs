using Prometheus.Client.Services;

namespace Prometheus.UnitTests;

public sealed class PrerenderIdleDelayTests
{
    private static readonly TimeSpan Baseline = TimeSpan.FromSeconds(5);

    [Fact]
    public void WaitsLongerAfterRapidEditsAndReturnsToBaselineAfterAnIsolatedEdit()
    {
        var delay = new PrerenderIdleDelay();
        delay.RecordActivity(TimeSpan.Zero, Baseline, edited: true);
        Assert.Equal(TimeSpan.FromSeconds(5), delay.Remaining(TimeSpan.Zero, Baseline));

        delay.RecordActivity(TimeSpan.FromSeconds(1), Baseline, edited: true);
        delay.RecordActivity(TimeSpan.FromSeconds(2), Baseline, edited: true);
        Assert.Equal(TimeSpan.FromSeconds(5), delay.Remaining(TimeSpan.FromSeconds(7), Baseline));
        Assert.Equal(TimeSpan.Zero, delay.Remaining(TimeSpan.FromSeconds(12), Baseline));

        delay.RecordActivity(TimeSpan.FromSeconds(20), Baseline, edited: true);
        Assert.Equal(Baseline, delay.Remaining(TimeSpan.FromSeconds(20), Baseline));
    }

    [Fact]
    public void ActivityPostponesTheDeadlineWithoutCountingAsAnEditAndBurstsAreCapped()
    {
        var delay = new PrerenderIdleDelay();
        delay.RecordActivity(TimeSpan.FromSeconds(2), Baseline, edited: false);
        delay.RecordActivity(TimeSpan.FromSeconds(4), Baseline, edited: false);
        Assert.Equal(Baseline, delay.Remaining(TimeSpan.FromSeconds(4), Baseline));

        for (var second = 5; second <= 12; second++)
            delay.RecordActivity(TimeSpan.FromSeconds(second), Baseline, edited: true);
        Assert.Equal(TimeSpan.FromSeconds(15), delay.Remaining(TimeSpan.FromSeconds(12), Baseline));
    }
}

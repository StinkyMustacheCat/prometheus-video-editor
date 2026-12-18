using Prometheus.Client.Services;

namespace Prometheus.UnitTests;

public sealed class MediaEnginePollingPolicyTests
{
    [Fact]
    public void PollingActivatesAfterSustainedOrSevereDelayAndResetsOnPause()
    {
        var policy = new MediaEnginePollingPolicy();
        policy.SetFrameRate(60);
        policy.Observe(1.0, 0.9);
        Assert.False(policy.Active);
        policy.Observe(1.2, 1.0);
        Assert.False(policy.Active);
        policy.Observe(1.3, 1.25);
        Assert.False(policy.Active);
        policy.Observe(1.5, 1.35);
        Assert.False(policy.Active);
        policy.Observe(1.6, 1.4);
        Assert.True(policy.Active);

        policy.Observe(2.0, 2.0);
        Assert.True(policy.Active);
        policy.Reset();
        Assert.False(policy.Active);
        policy.Observe(3.0, 2.5);
        Assert.True(policy.Active);
    }

    [Fact]
    public void SlowSourcesCanLegitimatelyReuseFramesForLonger()
    {
        var policy = new MediaEnginePollingPolicy();
        policy.SetFrameRate(2);
        policy.Observe(1.0, 0.5);
        policy.Observe(1.4, 1.0);
        Assert.False(policy.Active);
        policy.Observe(2.0, 1.0);
        Assert.False(policy.Active);
        policy.Observe(2.1, 1.0);
        Assert.True(policy.Active);

        policy.SetFrameRate(0);
        Assert.False(policy.Active);
        policy.Observe(4.0, double.NaN);
        Assert.False(policy.Active);
        policy.Observe(4.0, 3.5);
        Assert.True(policy.Active);
    }
}

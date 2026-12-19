using System.Text.Json;
using Prometheus.Client.Services;

namespace Prometheus.UnitTests;

public class PlaybackPresentationDiagnosticsTests
{
    [Fact]
    public void PresentationPhasesAreOptionalAndReportedIndependently()
    {
        var run = new PlaybackDiagnostics.Run(0);
        Assert.False(run.PresentationSurfacesRecorded);
        run.Present(0, 30, 0, 30, 832, 468, Ms(2), Ms(50), Ms(48), Ms(46));
        var withoutTrace = JsonSerializer.SerializeToElement(run.Describe());
        Assert.Equal(JsonValueKind.Null, withoutTrace.GetProperty("p95_presentation_queue_ms").ValueKind);
        Assert.Equal(JsonValueKind.Null, withoutTrace.GetProperty("p95_presentation_server_ms").ValueKind);
        Assert.Equal(JsonValueKind.Null, withoutTrace.GetProperty("p95_presentation_resume_ms").ValueKind);

        run.RecordPresentationSurfaces(["first-surface"]);
        run.RecordPresentationSurfaces(["replacement-surface"]);
        Assert.True(run.PresentationSurfacesRecorded);
        run.Present(1.0 / 30, 30, 0, 30, 832, 468, Ms(2), Ms(35), Ms(33), Ms(30),
            Ms(10), Ms(19), Ms(1));
        var traced = JsonSerializer.SerializeToElement(run.Describe());
        Assert.Equal(46, traced.GetProperty("p95_presentation_wait_ms").GetDouble());
        Assert.Equal(10, traced.GetProperty("p95_presentation_queue_ms").GetDouble());
        Assert.Equal(19, traced.GetProperty("p95_presentation_server_ms").GetDouble());
        Assert.Equal(1, traced.GetProperty("p95_presentation_resume_ms").GetDouble());
        Assert.Equal("first-surface", traced.GetProperty("presentation_surfaces")[0].GetString());
    }

    private static TimeSpan Ms(double value) => TimeSpan.FromMilliseconds(value);
}

using Prometheus.Client.Services;
using Prometheus.Core.Model;
using Prometheus.Core.Primitives;
using Prometheus.Core.Storage;
using Prometheus.Core.Timeline;

namespace Prometheus.UnitTests;

public class PrerenderPlanTests
{
    [Fact]
    public void TimelineAndExportShareStableKeysAndInvalidateOnlyChangedPictures()
    {
        var project = ProjectStore.CreateNew();
        var sequence = project.ActiveSequence!;
        sequence.Width = 640;
        sequence.Height = 360;
        sequence.Fps = new Rational(30, 1);
        var v1 = sequence.Tracks.Single(track => track.Name == "V1");
        var color = GeneratedSolidColor.Create("#183260", sequence.Width, sequence.Height);
        project.Assets.Add(color);
        ImportPlacement.PlaceAsset(project, color.Id, v1.Id, 0, selectedDuration: 12);
        var first = TitlePlacement.Add(project, 0, new TitleBox(.5, .5, .8), "Primero");
        TitlePlacement.Add(project, 6, new TitleBox(.5, .5, .8), "Segundo");
        sequence.MarkInSeconds = 6;
        sequence.MarkOutSeconds = 11;
        var options = new GpuExportOptions(false, 12, 192, Encoder: ExportEncoder.Cpu);

        var timeline = Build(options, 0, 12);
        var export = Build(options, 6, 11);
        Assert.All(export, span => Assert.Contains(timeline, item => item.Key == span.Key));
        Assert.Contains(timeline, span => !span.Heavy && span.Start == 5 && span.End == 6);
        Assert.All(timeline.Where(span => span.Start < 5), span => Assert.True(span.Heavy));
        Assert.Equal(new[] { 0d, 6d, 8d, 5d, 11d }, PrerenderPlan.Prioritize(timeline.Reverse())
            .Where(span => span.HasPicture).Select(span => span.Start));

        GeneratedText.UpdateClip(project, first, new TextOverlay { Content = "Editado" });
        var changed = Build(options, 0, 12);
        Assert.NotEqual(timeline[0].Key, changed[0].Key);
        Assert.Equal(timeline.Skip(1).Select(span => span.Key), changed.Skip(1).Select(span => span.Key));

        var differentAudio = Build(options with { AudioBitrateKbps = 320 }, 0, 12);
        var differentVideo = Build(options with { VideoBitrateMbps = 16 }, 0, 12);
        Assert.Equal(changed.Select(span => span.Key), differentAudio.Select(span => span.Key));
        Assert.DoesNotContain(differentVideo, span => changed.Any(old => old.Key == span.Key));

        var proRes = new PrerenderSettings(Format: ExportFormat.ProRes4444, Encoder: ExportEncoder.Gpu, VideoMbps: 24)
            .Options(sequence);
        Assert.Equal(ExportFormat.Mp4, new PrerenderSettings().Options(sequence).Format);
        Assert.Equal(ExportEncoder.Cpu, proRes.Encoder);
        var alpha = Build(proRes, 0, 12);
        Assert.Equal(changed.Select(span => (span.FirstFrame, span.Frames, span.Heavy)),
            alpha.Select(span => (span.FirstFrame, span.Frames, span.Heavy)));
        Assert.DoesNotContain(alpha, span => changed.Any(old => old.Key == span.Key));
        Assert.Equal(alpha.Select(span => span.Key), Build(proRes with { Encoder = ExportEncoder.Automatic,
            VideoBitrateMbps = 18 }, 0, 12).Select(span => span.Key));

        IReadOnlyList<PrerenderSpan> Build(GpuExportOptions profile, double start, double end) =>
            PrerenderPlan.Build(project, null, new ExportMediaPlan(project, null, start, end, false, planAudio: false),
                ExportPresentation.OutputSequence(sequence, profile), profile, start, end);
    }
}

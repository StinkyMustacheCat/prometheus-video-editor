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

    [Fact]
    public void CapsuleCutAndMoveReuseSourceAlignedChunks()
    {
        var (project, capsule) = MakeCapsule();
        var sequence = project.ActiveSequence!;
        var original = BuildCapsule(project);
        Assert.Equal(new[] { 8d, 8d, 4d }, original.Select(span => span.End - span.Start));

        var right = Assert.Single(CollisionEngine.SplitLinkedClips(sequence, capsule.Id, 13));
        Assert.Equal(original.Select(span => span.Key), BuildCapsule(project).Select(span => span.Key));

        // Both halves moved to new timeline offsets, and the cut fell inside a cached chunk.
        capsule.TimelineStart = Rational.Time(3);
        right.TimelineStart = Rational.Time(25);
        var moved = BuildCapsule(project);
        Assert.Contains(moved, span => span.Start == 3 && span.End == 11 && span.Key == original[0].Key);
        Assert.Contains(moved, span => span.Start == 28 && span.End == 32 && span.Key == original[2].Key);
        Assert.DoesNotContain(moved, span => span.Key == original[1].Key);
        Assert.Equal(2, moved.Count(span => original.All(old => old.Key != span.Key)));

        // A new layer makes those frames a different composite.
        TitlePlacement.Add(project, 3, new TitleBox(.5, .5, .8), "Sobre la cápsula");
        var composite = BuildCapsule(project);
        Assert.DoesNotContain(composite, span => span.Key == original[0].Key);
        Assert.Contains(composite, span => span.Key == original[2].Key);
    }

    [Fact]
    public void CapsuleVisualChangeInvalidatesItsCachedFrames()
    {
        var (project, capsule) = MakeCapsule();
        var original = BuildCapsule(project);
        capsule.NestedContent!.Clips.Single().Visual.PositionX = .1;
        var changed = BuildCapsule(project);
        Assert.Equal(original.Select(span => (span.Start, span.End)), changed.Select(span => (span.Start, span.End)));
        Assert.DoesNotContain(changed, span => original.Any(old => old.Key == span.Key));
    }

    [Fact]
    public void EmptyCapsuleAndGapsHaveNoPrerenderPicture()
    {
        var (project, capsule) = MakeCapsule();
        var sequence = project.ActiveSequence!;
        var child = capsule.NestedContent!.Clips.Single();
        child.TimelineStart = Rational.Time(4);
        child.Duration = Rational.Time(5);
        var visible = BuildCapsule(project);
        Assert.Equal(5, visible.Sum(span => span.End - span.Start));
        Assert.Equal(4, visible[0].Start);
        Assert.Equal(9, visible[^1].End);

        capsule.NestedContent.Tracks.Single(track => track.Id == child.TrackId).Enabled = false;
        Assert.Empty(BuildCapsule(project));
        Assert.Empty(PrerenderController.InspectBars(project, null, new PrerenderSettings(), default));
        sequence.Clips.Clear();
        Assert.Empty(PrerenderController.InspectBars(project, null, new PrerenderSettings(), default));
    }


    [Fact]
    public void OpaqueLayerKeepsTheSameCacheAcrossHiddenEditsAndRestoresDependenciesWhenRevealed()
    {
        var project = ProjectStore.CreateNew();
        var sequence = project.ActiveSequence!;
        sequence.Width = 320;
        sequence.Height = 180;
        sequence.Fps = new Rational(30, 1);
        var bottom = sequence.Tracks.First(track => track.Kind == "video");
        var top = CollisionEngine.AddTrack(sequence, "video");
        var lower = GeneratedSolidColor.Create("#FF0000", 320, 180);
        var upper = GeneratedSolidColor.Create("#0044FF", 320, 180);
        project.Assets.AddRange([lower, upper]);
        ImportPlacement.PlaceAsset(project, lower.Id, bottom.Id, 0, selectedDuration: 6);
        ImportPlacement.PlaceAsset(project, upper.Id, top.Id, 0, selectedDuration: 6);
        var clip = sequence.Clips.Single(item => item.AssetId == upper.Id);
        var covered = Assert.Single(BuildCapsule(project));
        Assert.False(covered.Heavy);
        Assert.Equal(clip.Id, covered.CoveringClipId);
        Assert.Equal(clip.Id, Assert.Single(covered.VisibleClipIds!));

        var hidden = sequence.Clips.Single(item => item.AssetId == lower.Id);
        CollisionEngine.SplitLinkedClips(sequence, hidden.Id, 3);
        GeneratedSolidColor.SetColor(lower, "#00FF00");
        Assert.Equal(covered.Key, Assert.Single(BuildCapsule(project)).Key);

        clip.Visual.BlendMode = "multiply";
        Assert.All(BuildCapsule(project), span =>
        {
            Assert.True(span.Heavy);
            Assert.Null(span.CoveringClipId);
        });
        clip.Visual.BlendMode = "normal";
        clip.Visual.Opacity = .5;
        Assert.All(BuildCapsule(project), span => Assert.Null(span.CoveringClipId));
        clip.Visual.Opacity = 1;
        clip.Visual.PositionX = .25;
        Assert.All(BuildCapsule(project), span => Assert.Null(span.CoveringClipId));
        clip.Visual.PositionX = 0;
        clip.Effects.Add(new EffectInstance { EffectId = "prometheus.geometry.crop" });
        Assert.All(BuildCapsule(project), span => Assert.Null(span.CoveringClipId));
    }

    private static IReadOnlyList<PrerenderSpan> BuildCapsule(Project project)
    {
        var sequence = project.ActiveSequence!;
        var options = new GpuExportOptions(false, 12, 192, Encoder: ExportEncoder.Cpu);
        var end = sequence.DurationSeconds;
        var media = new ExportMediaPlan(project, null, 0, end, false, planAudio: false);
        return PrerenderPlan.Build(project, null, media, ExportPresentation.OutputSequence(sequence, options),
            options, 0, end).Where(span => span.HasPicture).ToArray();
    }

    private static (Project Project, Clip Capsule) MakeCapsule()
    {
        var project = ProjectStore.CreateNew();
        var sequence = project.ActiveSequence!;
        sequence.Width = 640;
        sequence.Height = 360;
        sequence.Fps = new Rational(30, 1);
        var color = GeneratedSolidColor.Create("#183260", sequence.Width, sequence.Height);
        project.Assets.Add(color);
        var lane = sequence.Tracks.Single(track => track.Name == "V1");
        ImportPlacement.PlaceAsset(project, color.Id, lane.Id, 0, selectedDuration: 20);
        var id = NestedMediaOperations.Create(project, [sequence.Clips.Single().Id], "Cápsula sintética");
        return (project, sequence.Clips.Single(clip => clip.Id == id));
    }

}

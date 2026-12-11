using System.Diagnostics;
using Prometheus.Client.Services;
using Prometheus.Core.Model;
using Prometheus.Core.Primitives;
using Prometheus.Core.Storage;
using Prometheus.Core.Timeline;
using Prometheus.Core.Undo;

namespace Prometheus.UnitTests;

public class VideoTransitionTests
{
    [Fact]
    public void DissolveUsesRealSourceHandlesAtSequenceFrameRateAndRetainsTheCutOnSplit()
    {
        var project = ProjectStore.CreateNew();
        var sequence = project.ActiveSequence!;
        sequence.Fps = new Rational(30, 1);
        var track = sequence.Tracks.First(t => t.Kind == "video");
        var left = AddClip(project, track, 2, 1.8, 2, 4);
        var right = AddClip(project, track, 4, 0.4, 2, 4);
        var transition = VideoTransitionOperations.Apply(project, left.Id, right.Id, VideoTransitionOperations.Dissolve, 40);
        Assert.Equal(13, transition.DurationFrames);
        var window = VideoTransitionOperations.Window(sequence, transition)!;
        Assert.Equal(4, window.Cut);
        Assert.Equal(4 - 7d / 30, window.Start, 6);
        var layers = NestedRenderPlan.At(project, window.Start, "video");
        Assert.Equal(2, layers.Count);
        Assert.Equal(0.4 - 7d / 30, layers.Single(l => l.Clip.Id == right.Id).SourceSeconds, 6);
        Assert.Contains(window.Start, NestedRenderPlan.UpcomingStarts(project, 3, 4, "video"));
        Assert.True(NestedRenderTree.NeedsGroupComposition(layers, sequence));
        var node = Assert.Single(NestedRenderTree.Build(layers, sequence));
        Assert.Equal(1, node.Transition!.LeftWeight);
        Assert.Equal(0, node.Transition.RightWeight);
        Assert.Null(Assert.Single(NestedRenderPlan.At(project, window.End, "video")).Transition);

        var undo = new UndoRedoManager(project);
        undo.Commit(candidate => CollisionEngine.SplitClip(candidate.ActiveSequence!, left.Id, 3), "Dividir medio");
        var updated = undo.CurrentProject.ActiveSequence!;
        var updatedTransition = Assert.Single(updated.VideoTransitions);
        Assert.NotEqual(left.Id, updatedTransition.LeftClipId);
        Assert.Equal(4, VideoTransitionOperations.Window(updated, updatedTransition)!.Cut);
        Assert.True(undo.Undo());
        Assert.Equal(left.Id, Assert.Single(undo.CurrentProject.ActiveSequence!.VideoTransitions).LeftClipId);
    }

    [Fact]
    public void DipsWorkWithoutHandlesAndTransitionCopiesPersistWithTheRightClips()
    {
        var project = ProjectStore.CreateNew();
        var sequence = project.ActiveSequence!;
        var track = sequence.Tracks.First(t => t.Kind == "video");
        var left = AddClip(project, track, 0, 0, 2, 2);
        var right = AddClip(project, track, 2, 0, 2, 2);
        Assert.Throws<InvalidOperationException>(() =>
            VideoTransitionOperations.Apply(project, left.Id, right.Id, VideoTransitionOperations.Dissolve));
        var white = VideoTransitionOperations.Apply(project, left.Id, right.Id, VideoTransitionOperations.DipWhite, 24);
        var frame = Assert.Single(VideoTransitionOperations.FramesAt(sequence, 2));
        Assert.Equal(1, frame.SolidWeight);
        Assert.Equal(0, frame.LeftWeight + frame.RightWeight);

        var restored = ProjectStore.Deserialize(ProjectStore.Serialize(project));
        var copy = SequenceOperations.Duplicate(restored, sequence.Id);
        var copied = Assert.Single(copy.VideoTransitions);
        Assert.NotEqual(white.Id, copied.Id);
        Assert.NotEqual(left.Id, copied.LeftClipId);
        Assert.Equal(24, copied.DurationFrames);
        Assert.Equal(2, VideoTransitionOperations.Window(copy, copied)!.Cut);

        var undo = new UndoRedoManager(restored);
        undo.Commit(p => p.ActiveSequence!.Clips.RemoveAll(c => c.Id == copied.LeftClipId), "Quitar medio");
        Assert.Empty(undo.CurrentProject.ActiveSequence!.VideoTransitions);
        Assert.True(undo.Undo());
        Assert.Single(undo.CurrentProject.ActiveSequence!.VideoTransitions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RepeatedEdgeDissolvePlaysBothSidesWithoutExtendingTheSource(bool nested)
    {
        var project = ProjectStore.CreateNew();
        var sequence = project.ActiveSequence!;
        sequence.Fps = new Rational(30, 1);
        var track = sequence.Tracks.First(t => t.Kind == "video");
        var source = AddClip(project, track, 0, 0, 2, 2);
        var leftId = nested ? NestedMediaOperations.Create(project, [source.Id]) : source.Id;
        var left = sequence.Clips.Single(c => c.Id == leftId);
        track = sequence.Tracks.Single(t => t.Id == left.TrackId);
        var right = AddClip(project, track, 2, 0, 2, 2);
        var transition = VideoTransitionOperations.Apply(project, left.Id, right.Id, VideoTransitionOperations.Dissolve,
            16, repeatEdgeFrames: true);
        var window = VideoTransitionOperations.Window(sequence, transition)!;
        Assert.Equal(16, transition.DurationFrames);
        Assert.Equal(2, window.Cut);
        Assert.Equal(2, left.EndSeconds);
        Assert.Equal(2, right.TimelineStart.Seconds);

        var early = NestedRenderPlan.At(project, window.Start + 1d / 30, "video");
        var late = NestedRenderPlan.At(project, window.End - 1d / 30, "video");
        Assert.Equal(2, early.Count);
        Assert.Equal(2, late.Count);
        Assert.Equal(0, early.Single(layer => layer.Clip.Id == right.Id).SourceSeconds, 6);
        Assert.Equal(2 - 1d / 30, late.Single(layer => layer.Clip.Id == source.Id).SourceSeconds, 6);
        Assert.NotNull(Assert.Single(NestedRenderTree.Build(late, sequence)).Transition);

        var restored = ProjectStore.Deserialize(ProjectStore.Serialize(project));
        var copy = SequenceOperations.Duplicate(restored, sequence.Id);
        Assert.True(Assert.Single(copy.VideoTransitions).RepeatEdgeFrames);
        Assert.Equal(16, Assert.Single(copy.VideoTransitions).DurationFrames);
    }

    [Fact]
    public void RepeatedEdgeDissolveConsumesAvailableHandlesBeforeRepeating()
    {
        var project = ProjectStore.CreateNew();
        var sequence = project.ActiveSequence!;
        sequence.Fps = new Rational(30, 1);
        var track = sequence.Tracks.First(t => t.Kind == "video");
        var left = AddClip(project, track, 0, 0, 2, 2.1);
        var right = AddClip(project, track, 2, .1, 2, 4);
        VideoTransitionOperations.Apply(project, left.Id, right.Id, VideoTransitionOperations.Dissolve,
            18, repeatEdgeFrames: true);

        double Sample(double time, Clip clip) => NestedRenderPlan.At(project, time, "video")
            .Single(layer => layer.Clip.Id == clip.Id).SourceSeconds;
        Assert.Equal(.1 - 1d / 30, Sample(2 - 1d / 30, right), 6);
        Assert.Equal(0, Sample(2 - 5d / 30, right), 6);
        Assert.Equal(2 + 1d / 30, Sample(2 + 1d / 30, left), 6);
        Assert.Equal(2 + 2d / 30, Sample(2 + 5d / 30, left), 6);
    }

    [Fact]
    public void NestedInternalDissolveSurvivesEditingSavingAndUnnesting()
    {
        var project = ProjectStore.CreateNew();
        var sequence = project.ActiveSequence!;
        sequence.Fps = new Rational(30, 1);
        var track = sequence.Tracks.First(t => t.Kind == "video");
        var left = AddClip(project, track, 1, 0, 2, 2);
        var right = AddClip(project, track, 3, 0, 2, 2);
        var outerId = NestedMediaOperations.Create(project, [left.Id, right.Id]);
        NestedMediaOperations.SetVideoTransition(project, outerId, left.Id, right.Id, VideoTransitionOperations.Dissolve, true,
            durationFrames: 14);

        var restored = ProjectStore.Deserialize(ProjectStore.Serialize(project));
        var restoredSequence = restored.ActiveSequence!;
        var outer = restoredSequence.Clips.Single(c => c.Id == outerId);
        var transition = Assert.Single(outer.NestedContent!.VideoTransitions);
        Assert.True(transition.RepeatEdgeFrames);
        Assert.Equal(14, transition.DurationFrames);
        Assert.Contains(3 - 7d / 30, NestedRenderPlan.UpcomingStarts(restored, 2, 3, "video"));
        var layers = NestedRenderPlan.At(restored, 3 - 1d / 30, "video");
        Assert.Equal(2, layers.Count);
        Assert.True(NestedRenderTree.NeedsGroupComposition(layers, restoredSequence));
        var renderGroup = Assert.Single(NestedRenderTree.Build(layers, restoredSequence));
        Assert.Equal(outerId, renderGroup.Clip.Id);
        var inner = Assert.Single(renderGroup.Children);
        Assert.Equal(transition.Id, inner.Transition!.Window.Transition.Id);
        Assert.Equal(2, inner.Children.Count);

        NestedMediaOperations.Unnest(restored, outerId);
        var expanded = Assert.Single(restoredSequence.VideoTransitions);
        Assert.True(expanded.RepeatEdgeFrames);
        Assert.Equal(14, expanded.DurationFrames);
        Assert.Equal(3, VideoTransitionOperations.Window(restoredSequence, expanded)!.Cut, 6);
    }

    [Fact]
    public void AnOuterTransitionComposesAnExistingInternalTransitionAtItsOwnDepth()
    {
        var project = ProjectStore.CreateNew();
        var sequence = project.ActiveSequence!;
        sequence.Fps = new Rational(30, 1);
        var track = sequence.Tracks.First(t => t.Kind == "video");
        var left = AddClip(project, track, 0, 0, 2, 2);
        var right = AddClip(project, track, 2, 0, 2, 2);
        VideoTransitionOperations.Apply(project, left.Id, right.Id, VideoTransitionOperations.Dissolve, 20, repeatEdgeFrames: true);
        var outerId = NestedMediaOperations.Create(project, [left.Id, right.Id]);
        var outer = sequence.Clips.Single(c => c.Id == outerId);
        Assert.Empty(sequence.VideoTransitions);
        var inside = Assert.Single(outer.NestedContent!.VideoTransitions);
        outer.Duration = Rational.Time(2);
        var following = AddClip(project, sequence.Tracks.Single(t => t.Id == outer.TrackId), 2, 0, 2, 2);
        var outside = VideoTransitionOperations.Apply(project, outer.Id, following.Id,
            VideoTransitionOperations.Dissolve, 12, repeatEdgeFrames: true);

        var layers = NestedRenderPlan.At(project, 2 - 2d / 30, "video");
        Assert.Equal(3, layers.Count);
        var root = Assert.Single(NestedRenderTree.Build(layers, sequence));
        Assert.Equal(outside.Id, root.Transition!.Window.Transition.Id);
        var group = root.Children.Single(node => node.Clip.Id == outer.Id);
        Assert.Equal(inside.Id, Assert.Single(group.Children).Transition!.Window.Transition.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GpuExportComposesBothVideoSourcesAtACutWithoutSourceHandles(bool nested)
    {
        if (!OperatingSystem.IsWindows()) return;
        var token = Path.Combine(Path.GetTempPath(), "prometheus-edge-" + Guid.NewGuid().ToString("N"));
        var outgoing = token + "-red.mp4";
        var incoming = token + "-blue.mp4";
        try
        {
            await WriteVideo(outgoing, "red");
            await WriteVideo(incoming, "blue");
            var project = ProjectStore.CreateNew();
            var sequence = project.ActiveSequence!;
            sequence.Fps = new Rational(30, 1);
            sequence.Width = 64;
            sequence.Height = 64;
            var track = sequence.Tracks.First(t => t.Kind == "video");
            var left = AddClip(project, track, 0, 0, 1, 1);
            var right = AddClip(project, track, 1, 0, 1, 1);
            project.Assets.Single(a => a.Id == left.AssetId).Source.Uri = outgoing;
            project.Assets.Single(a => a.Id == right.AssetId).Source.Uri = incoming;
            if (nested)
            {
                var outer = NestedMediaOperations.Create(project, [left.Id, right.Id]);
                NestedMediaOperations.SetVideoTransition(project, outer, left.Id, right.Id, VideoTransitionOperations.Dissolve,
                    true, durationFrames: 12);
            }
            else VideoTransitionOperations.Apply(project, left.Id, right.Id, VideoTransitionOperations.Dissolve,
                12, repeatEdgeFrames: true);

            using var renderer = new GpuExportFrameRenderer(project, null);
            await renderer.RenderAsync(1);
            using var frame = renderer.Readback();
            var pixel = frame.GetPixel(32, 32);
            Assert.InRange((int)pixel.Red, 80, 180);
            Assert.InRange((int)pixel.Blue, 80, 180);
            Assert.InRange((int)pixel.Green, 0, 8);
        }
        finally
        {
            File.Delete(outgoing);
            File.Delete(incoming);
        }

        static async Task WriteVideo(string path, string color)
        {
            using var process = new Process { StartInfo = new ProcessStartInfo(LocalMediaService.Tool("ffmpeg"))
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true
            }};
            foreach (var argument in new[] { "-v", "error", "-f", "lavfi", "-i", $"color={color}:size=64x64:rate=30",
                "-t", "1", "-pix_fmt", "yuv420p", "-c:v", "libx264", path })
                process.StartInfo.ArgumentList.Add(argument);
            process.Start();
            var error = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            Assert.True(process.ExitCode == 0, error);
        }
    }

    private static Clip AddClip(Project project, Track track, double at, double sourceIn, double duration, double sourceDuration)
    {
        var stream = new StreamInfo { Id = Guid.NewGuid().ToString("N"), Kind = "video", Duration = Rational.Time(sourceDuration) };
        var asset = new Asset { Id = Guid.NewGuid().ToString("N"), Streams = [stream] };
        project.Assets.Add(asset);
        var clip = new Clip { AssetId = asset.Id, StreamId = stream.Id, TrackId = track.Id, TimelineStart = Rational.Time(at),
            SourceIn = Rational.Time(sourceIn), Duration = Rational.Time(duration) };
        project.ActiveSequence!.Clips.Add(clip);
        return clip;
    }
}

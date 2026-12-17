using Prometheus.Core.Model;
using Prometheus.Core.Primitives;
using Prometheus.Core.Storage;
using Prometheus.Core.Timeline;
using Prometheus.Core.Undo;

namespace Prometheus.UnitTests;

public sealed class RippleEditingTests
{
    [Fact]
    public void SelectedGapMovesAllLaterMediaWhileKeepingMusicThatCrossesIt()
    {
        var sequence = ProjectStore.CreateNew().ActiveSequence!;
        var video = sequence.Tracks.First(track => track.Kind == "video");
        var music = sequence.Tracks.First(track => track.Kind == "audio");
        var voice = CollisionEngine.AddTrack(sequence, "audio");
        Add(sequence, video, "before", 0, 2);
        Add(sequence, music, "music", 0, 10);
        var picture = Add(sequence, video, "picture", 4, 2);
        var dialogue = Add(sequence, voice, "dialogue", 5, 2);
        ClipLinkOperations.Link(sequence, [picture.Id, dialogue.Id]);

        Assert.True(CollisionEngine.RippleDeleteGap(sequence, video.Id, 2, 4, allTracks: true));
        Assert.Equal(2, picture.TimelineStart.Seconds);
        Assert.Equal(3, dialogue.TimelineStart.Seconds);
        Assert.Equal(10, sequence.DurationSeconds);
        Assert.Equal(2, Assert.Single(sequence.LinkGroups).ClipIds.Count);
    }

    [Fact]
    public void ClosingAllGapsRespectsDisabledMediaAndPreservesSyncThroughUndo()
    {
        var project = ProjectStore.CreateNew();
        var sequence = project.ActiveSequence!;
        var video = sequence.Tracks.First(track => track.Kind == "video");
        var audio = sequence.Tracks.First(track => track.Kind == "audio");
        var asset = new Asset { Id = "Synthetic" };
        project.Assets.Add(asset);
        Add(sequence, video, "first", 0, 2);
        Add(sequence, audio, "hidden", 3, 1).Enabled = false;
        Add(sequence, video, "last", 6, 2);
        Add(sequence, audio, "last-a", 6, 2);
        ClipLinkOperations.Link(sequence, ["last", "last-a"]);
        var history = new UndoRedoManager(project);

        history.Commit(p => Assert.Equal((2, 0), CollisionEngine.CloseAllGaps(p.ActiveSequence!)), "Cerrar huecos");
        Assert.Equal(new[] { 0d, 2d, 3d, 3d }, Starts(history.CurrentProject.ActiveSequence!));
        history.Undo();
        Assert.Equal(new[] { 0d, 3d, 6d, 6d }, Starts(history.CurrentProject.ActiveSequence!));
        history.Redo();
        Assert.Equal(new[] { 0d, 2d, 3d, 3d }, Starts(history.CurrentProject.ActiveSequence!));
    }

    [Fact]
    public void MultipleRippleDeletesMoveOnlyTheSelectedDurationsAndRollbackOnCollision()
    {
        var sequence = ProjectStore.CreateNew().ActiveSequence!;
        var video = sequence.Tracks.First(track => track.Kind == "video");
        var audio = sequence.Tracks.First(track => track.Kind == "audio");
        Add(sequence, video, "remove-first", 2, 2);
        var between = Add(sequence, video, "between", 4, 2);
        Add(sequence, video, "remove-second", 6, 2);
        Add(sequence, audio, "remove-second-a", 6, 2);
        var last = Add(sequence, video, "last", 8, 2);
        var obstacle = Add(sequence, audio, "obstacle", 0, 4);
        var laterAudio = Add(sequence, audio, "later", 4, 2);
        ClipLinkOperations.Link(sequence, ["remove-second", "remove-second-a"]);

        var starts = Starts(sequence);
        Assert.Throws<InvalidOperationException>(() =>
            CollisionEngine.RippleDeleteClips(sequence, ["remove-first", "remove-second"]));
        Assert.Equal(starts, Starts(sequence));
        Assert.Equal(2, Assert.Single(sequence.LinkGroups).ClipIds.Count);

        sequence.Clips.Remove(obstacle);
        CollisionEngine.RippleDeleteClips(sequence, ["remove-first", "remove-second"]);
        Assert.Equal(3, sequence.Clips.Count);
        Assert.Empty(sequence.LinkGroups);
        Assert.Equal(2, between.TimelineStart.Seconds);
        Assert.Equal(2, laterAudio.TimelineStart.Seconds);
        Assert.Equal(4, last.TimelineStart.Seconds);
    }

    private static Clip Add(Sequence sequence, Track track, string id, double start, double duration)
    {
        var clip = new Clip { Id = id, Name = id, TrackId = track.Id, AssetId = "Synthetic",
            TimelineStart = Rational.Time(start), Duration = Rational.Time(duration) };
        sequence.Clips.Add(clip);
        return clip;
    }

    private static double[] Starts(Sequence sequence) => sequence.Clips.Select(clip => clip.TimelineStart.Seconds).ToArray();
}


using Prometheus.Core.Model;
using Prometheus.Core.Primitives;
using Prometheus.Core.Storage;
using Prometheus.Core.Timeline;

namespace Prometheus.UnitTests;

public sealed class ClipLinkRegressionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OverlappingLinksRoundTripWithoutEditingSource(bool nested)
    {
        var directory = Directory.CreateTempSubdirectory("prometheus-h04-");
        try
        {
            var project = ProjectStore.CreateNew();
            var sequence = project.ActiveSequence!;
            var media = Path.Combine(directory.FullName, "Synthetic.mp4");
            File.WriteAllBytes(media, [1]);
            var picture = new StreamInfo { Id = "v", Kind = "video", Width = 320, Height = 180, Duration = Rational.Time(4) };
            var audio = new StreamInfo { Id = "a", Kind = "audio", Channels = 1, SampleRate = 48000, Duration = Rational.Time(4) };
            project.Assets.Add(new Asset { Id = "source", Name = "Synthetic", Source = new MediaSource { Kind = "local", Uri = media },
                Streams = [picture, audio] });
            var videoTrack = sequence.Tracks.First(track => track.Kind == "video");
            var audioTrack = sequence.Tracks.First(track => track.Kind == "audio");
            sequence.Clips.AddRange([MakeClip("v", videoTrack, picture), MakeClip("a", audioTrack, audio)]);
            sequence.LinkGroups.Add(new LinkGroup { ClipIds = ["v", "a"] });

            if (nested)
            {
                var id = NestedMediaOperations.Create(project, ["v", "a"], "Synthetic nested");
                var interior = sequence.Clips.Single(clip => clip.Id == id).NestedContent!;
                interior.LinkGroups.Add(new LinkGroup { ClipIds = [.. interior.LinkGroups.Single().ClipIds] });
            }
            else
            {
                sequence.Clips.Add(MakeClip("later", audioTrack, audio, 2));
                sequence.LinkGroups.Add(new LinkGroup { ClipIds = ["a", "later", "missing"] });
            }
            sequence.LinkGroups.Add(new LinkGroup { ClipIds = [.. sequence.LinkGroups[0].ClipIds] });
            var original = ProjectStore.Serialize(project);

            var nativePath = Path.Combine(directory.FullName, "Synthetic.prproj");
            Assert.Contains(PremiereProjectExport.Write(project, null, nativePath), warning => warning.Contains("normalizaron"));
            Check(PremiereProjectDocument.Read(nativePath).ConvertSequence(0).Project);
            var xml = PremiereXmlExport.Create(project, null);
            Assert.Contains(xml.Warnings, warning => warning.Contains("normalizaron"));
            var xmlPath = Path.Combine(directory.FullName, "Synthetic.xml");
            xml.Document.Save(xmlPath);
            Check(PremiereXmlDocument.Read(xmlPath).ConvertSequence(0).Project);
            Assert.Equal(original, ProjectStore.Serialize(project));

            void Check(Project restored)
            {
                var result = restored.ActiveSequence!;
                Assert.Equal(nested ? 2 : 3, result.Clips.Count);
                Assert.Equal(result.Clips.Select(clip => clip.Id).Order(), Assert.Single(result.LinkGroups).ClipIds.Order());
                if (!nested) return;

                var children = result.Clips.Single(clip => clip.NestedRole == "video").NestedContent!;
                Assert.Equal(2, Assert.Single(children.LinkGroups).ClipIds.Count);
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void RepeatedLinkAndSplitPreserveDisjointSidesForLegacyGroups()
    {
        var sequence = ProjectStore.CreateNew().ActiveSequence!;
        var video = sequence.Tracks.First(track => track.Kind == "video");
        var audio = sequence.Tracks.First(track => track.Kind == "audio");
        sequence.Clips.AddRange([MakeClip("v", video), MakeClip("a", audio), MakeClip("third", audio)]);
        ClipLinkOperations.Link(sequence, ["v", "a"]);
        ClipLinkOperations.Link(sequence, ["a", "v"]);
        Assert.Single(sequence.LinkGroups);
        Assert.Throws<InvalidOperationException>(() => ClipLinkOperations.Link(sequence, ["a", "third"]));
        sequence.LinkGroups.Add(new LinkGroup { ClipIds = ["a", "third"] });
        audio.Locked = true;
        Assert.Empty(CollisionEngine.SplitLinkedClips(sequence, "v", 1));
        Assert.Equal(3, sequence.Clips.Count);
        audio.Locked = false;
        var right = CollisionEngine.SplitLinkedClips(sequence, "v", 1);
        Assert.Equal(3, right.Count);
        Assert.Equal(2, sequence.LinkGroups.Count);
        Assert.Equal(new[] { "a", "third", "v" }, sequence.LinkGroups[0].ClipIds.Order());
        Assert.Equal(right.Select(clip => clip.Id).Order(), sequence.LinkGroups[1].ClipIds.Order());
    }

    [Fact]
    public void AreaCutKeepsTheNewRightPieceLinkedToTrimmedAudio()
    {
        var sequence = ProjectStore.CreateNew().ActiveSequence!;
        var video = MakeClip("v", sequence.Tracks.First(track => track.Kind == "video"));
        video.Duration = Rational.Time(6);
        var audio = MakeClip("a", sequence.Tracks.First(track => track.Kind == "audio"), start: 2.5);
        sequence.Clips.AddRange([video, audio]);
        ClipLinkOperations.Link(sequence, ["v", "a"]);
        Assert.True(CollisionEngine.RangeTrim(sequence, 2, 3));

        var right = sequence.Clips.Single(clip => clip.TrackId == video.TrackId && clip.Id != video.Id);
        Assert.Equal(3, right.TimelineStart.Seconds);
        Assert.Equal(3, audio.TimelineStart.Seconds);
        Assert.Equal(new[] { audio.Id, right.Id }.Order(), Assert.Single(sequence.LinkGroups).ClipIds.Order());
    }

    [Fact]
    public void AreaCutAndRippleLeaveTheLeftEditorialGroupInPlace()
    {
        var sequence = ProjectStore.CreateNew().ActiveSequence!;
        var video = MakeClip("v", sequence.Tracks.First(track => track.Kind == "video"));
        var audio = MakeClip("a", sequence.Tracks.First(track => track.Kind == "audio"));
        video.Duration = audio.Duration = Rational.Time(6);
        sequence.Clips.AddRange([video, audio]);
        ClipLinkOperations.Link(sequence, [video.Id, audio.Id]);
        var originalGroup = EditGroupOperations.Group(sequence, [video.Id, audio.Id])!;

        Assert.True(CollisionEngine.RangeTrim(sequence, 2, 3));
        Assert.Equal(2, sequence.LinkGroups.Count);
        Assert.Equal(2, sequence.EditGroups.Count);
        Assert.Equal(new[] { audio.Id, video.Id }, originalGroup.ClipIds.Order());
        var right = sequence.Clips.Where(clip => clip.TimelineStart.Seconds == 3).ToArray();
        Assert.Equal(right.Select(clip => clip.Id).Order(),
            EditGroupOperations.Expand(sequence, [right[0].Id]).Order());

        Assert.True(CollisionEngine.RippleDeleteGap(sequence, video.TrackId, 2, 3, allTracks: true));
        Assert.Equal(0, video.TimelineStart.Seconds);
        Assert.Equal(0, audio.TimelineStart.Seconds);
        Assert.All(right, clip => Assert.Equal(2, clip.TimelineStart.Seconds));
    }

    private static Clip MakeClip(string id, Track track, StreamInfo? stream = null, double start = 0) => new()
    {
        Id = id, Name = id, TrackId = track.Id, AssetId = "source", StreamId = stream?.Id ?? id,
        TimelineStart = Rational.Time(start), Duration = Rational.Time(2)
    };
}


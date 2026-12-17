using Prometheus.Core.Model;
using Prometheus.Core.Primitives;
using Prometheus.Core.Storage;
using Prometheus.Core.Timeline;

namespace Prometheus.UnitTests;

public sealed class PremiereXmlExportTests
{
    [Fact]
    public void EditableNestedPlacementsKeepDistinctChildrenAndLinkedStereo()
    {
        var directory = Directory.CreateTempSubdirectory("premiere-export-nests-");
        try
        {
            var project = ProjectStore.CreateNew("Montaje");
            var sequence = project.ActiveSequence!;
            var source = Path.Combine(directory.FullName, "Compartido.mp4");
            File.WriteAllBytes(source, [1]);
            var video = new StreamInfo { Id = "v", Kind = "video", Duration = Rational.Time(8) };
            var audio = new StreamInfo { Id = "a", Kind = "audio", Channels = 2, Duration = Rational.Time(8) };
            project.Assets.Add(new Asset { Id = "original", Name = "Compartido", Streams = [video, audio],
                Source = new MediaSource { Uri = source } });
            foreach (var start in new[] { 0, 10 })
            {
                var clips = new[] { video, audio }.Select(stream => new Clip
                {
                    Name = start == 0 ? "Primer interior" : "Segundo interior",
                    TrackId = sequence.Tracks.First(track => track.Kind == stream.Kind).Id,
                    AssetId = "original", StreamId = stream.Id, TimelineStart = Rational.Time(start), Duration = Rational.Time(4)
                }).ToArray();
                sequence.Clips.AddRange(clips);
                sequence.LinkGroups.Add(new LinkGroup { ClipIds = clips.Select(clip => clip.Id).ToList() });
                var id = NestedMediaOperations.Create(project, clips.Select(clip => clip.Id), "Interior");
                var picture = sequence.Clips.Single(clip => clip.Id == id);
                var sound = NestedMediaOperations.Companion(sequence, picture)!;
                picture.SourceIn = sound.SourceIn = Rational.Time(start == 0 ? 0 : 1);
                picture.Duration = sound.Duration = Rational.Time(2);
            }

            var xml = Path.Combine(directory.FullName, "Intercambio.xml");
            var exported = PremiereXmlExport.Create(project, null);
            Assert.Empty(exported.Warnings);
            var nodes = exported.Document.Descendants("clipitem").ToArray();
            Assert.Equal(nodes.Length, nodes.Select(node => (string?)node.Attribute("id")).Distinct().Count());
            Assert.Single(exported.Document.Descendants("file"), node => node.Element("pathurl") != null);
            exported.Document.Save(xml);
            var input = PremiereXmlDocument.Read(xml);
            Assert.Equal(new[] { "Montaje 1", "Interior", "Interior 2" }, input.SequenceNames);
            var restored = input.ConvertSequence(0);
            Assert.Empty(restored.Warnings);
            var output = restored.Project.ActiveSequence!;
            var visuals = output.Clips.Where(clip => clip.NestedRole == "video").OrderBy(clip => clip.TimelineStart).ToArray();
            Assert.Equal(2, visuals.Length);
            Assert.NotEqual(visuals[0].AssetId, visuals[1].AssetId);
            Assert.Equal(new[] { Rational.Zero, Rational.One }, visuals.Select(clip => clip.SourceIn));
            Assert.Equal(new[] { "Primer interior", "Segundo interior" }, visuals.Select(clip => clip.NestedContent!.Clips[0].Name));
            Assert.All(visuals, clip =>
            {
                Assert.Equal(Rational.Time(2), clip.Duration);
                Assert.Equal(clip.SourceIn, NestedMediaOperations.Companion(output, clip)!.SourceIn);
            });
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void RoundTripKeepsMixedRateCutsLinksStereoAndCaptionSidecar()
    {
        var directory = Directory.CreateTempSubdirectory("premiere-export-");
        try
        {
            var project = ProjectStore.CreateNew("Intercambio");
            var sequence = project.ActiveSequence!;
            sequence.Width = 1920;
            sequence.Height = 1080;
            sequence.Fps = new Rational(30000, 1001);
            var video = sequence.Tracks.First(item => item.Kind == "video");
            var audio = sequence.Tracks.First(item => item.Kind == "audio");
            var mediaPath = Path.Combine(directory.FullName, "Fuente # estéreo.mp4");
            File.WriteAllBytes(mediaPath, [1]);
            var picture = new StreamInfo { Id = "picture", Kind = "video", Duration = Rational.Time(15), NominalFps = new Rational(60, 1) };
            var sound = new StreamInfo { Id = "sound", Kind = "audio", Ordinal = 1, Channels = 2, Duration = Rational.Time(15) };
            var asset = new Asset { Id = "asset", Name = "Fuente", Streams = [picture, sound],
                Source = new MediaSource { Kind = "local", Uri = mediaPath } };
            project.Assets.Add(asset);
            foreach (var start in new[] { 0, 50 })
            {
                Clip Add(Track track, StreamInfo stream)
                {
                    var item = new Clip { TrackId = track.Id, AssetId = asset.Id, StreamId = stream.Id, Name = "Corte " + start,
                        TimelineStart = new Rational(start, 1) / sequence.Fps,
                        Duration = new Rational(32, 1) / sequence.Fps, SourceIn = new Rational(13 * 1001, 30000) };
                    sequence.Clips.Add(item);
                    return item;
                }
                var left = Add(video, picture);
                var right = Add(audio, sound);
                right.AudioChannelRouting = new(1, 0);
                right.GainDb = -6;
                if (start == 0)
                {
                    left.Visual.AnchorX = .65;
                    left.Visual.AnchorY = .43;
                    left.Visual.PositionX = .1;
                    left.Visual.ScaleX = left.Visual.ScaleY = .85;
                }
                else
                {
                    KeyframeAnimation.Set(left, "visual.position_x", left.TimelineStart.Seconds + 8 / sequence.Fps.Seconds, -.15);
                    KeyframeAnimation.Set(left, "visual.position_x", left.TimelineStart.Seconds + 19 / sequence.Fps.Seconds, .22);
                    KeyframeAnimation.Set(left, "visual.position_y", left.TimelineStart.Seconds + 8 / sequence.Fps.Seconds, .08);
                    KeyframeAnimation.Set(left, "visual.position_y", left.TimelineStart.Seconds + 19 / sequence.Fps.Seconds, -.12);
                    KeyframeAnimation.Set(left, "visual.opacity", left.TimelineStart.Seconds + 8 / sequence.Fps.Seconds, .5);
                }
                sequence.LinkGroups.Add(new LinkGroup { ClipIds = [left.Id, right.Id] });
            }
            sequence.Markers.Add(new SequenceMarker { Name = "Marca precisa", Time = new Rational(50 * 1001, 30000) });
            SubtitleTrack.Add(project, "Línea ágil\nSegunda línea", 1.25, 1.5);
            var exported = PremiereXmlExport.Create(project, null);
            Assert.Empty(exported.Warnings);
            Assert.Contains("00:00:01,250 --> 00:00:02,750\r\nLínea ágil\r\nSegunda línea", exported.Subtitles);
            var document = exported.Document;
            var firstVideo = document.Descendants("video").First(videoNode => videoNode.Elements("track").Any())
                .Descendants("clipitem").First();
            Assert.Equal("30", (string?)firstVideo.Element("rate")?.Element("timebase"));
            Assert.Equal("13", (string?)firstVideo.Element("in"));
            Assert.Equal("45", (string?)firstVideo.Element("out"));
            Assert.Equal("60", (string?)Assert.Single(document.Descendants("file"), file => file.Element("rate") != null)
                .Element("rate")?.Element("timebase"));
            Assert.Contains(document.Descendants("keyframe"), key => (string?)key.Element("when") == "21");
            var xml = Path.Combine(directory.FullName, "Intercambio.xml");
            exported.Document.Save(xml);
            var restored = PremiereXmlDocument.Read(xml).ConvertSequence(0);
            Assert.Empty(restored.Warnings);
            var imported = restored.Project.ActiveSequence!;
            Assert.Equal(sequence.Fps, imported.Fps);
            Assert.Equal((1920, 1080), (imported.Width, imported.Height));
            Assert.Equal(mediaPath, Assert.Single(restored.Project.Assets).EffectiveLocator?.Path);
            Assert.Equal(sequence.Markers[0].Time, Assert.Single(imported.Markers).Time);
            Assert.Equal(4, imported.Clips.Count);
            Assert.Equal(2, imported.LinkGroups.Count);
            foreach (var original in sequence.Clips.Take(4))
            {
                var originalTrack = sequence.Tracks.Single(track => track.Id == original.TrackId);
                var copy = Assert.Single(imported.Clips.Where(clip => clip.Name == original.Name &&
                    imported.Tracks.Single(track => track.Id == clip.TrackId).Kind == originalTrack.Kind));
                Assert.Equal((original.TimelineStart, original.SourceIn, original.Duration),
                    (copy.TimelineStart, copy.SourceIn, copy.Duration));
                Assert.Equal(original.AudioChannelRouting, copy.AudioChannelRouting);
                Assert.Equal(original.GainDb, copy.GainDb, 6);
                Assert.Equal(original.Visual.AnchorX, copy.Visual.AnchorX, 6);
                Assert.Equal(original.Visual.AnchorY, copy.Visual.AnchorY, 6);
                Assert.Equal(original.Visual.PositionX, copy.Visual.PositionX, 6);
                Assert.Equal(original.Visual.ScaleY, copy.Visual.ScaleY, 6);
                Assert.Equal(original.KeyframeTracks.Count, copy.KeyframeTracks.Count);
                foreach (var track in original.KeyframeTracks)
                {
                    var importedTrack = Assert.Single(copy.KeyframeTracks, candidate => candidate.Target == track.Target);
                    Assert.Equal(track.Points.Count, importedTrack.Points.Count);
                    for (var i = 0; i < track.Points.Count; i++)
                    {
                        Assert.Equal(track.Points[i].TimeSeconds, importedTrack.Points[i].TimeSeconds, 6);
                        Assert.Equal(track.Points[i].Value, importedTrack.Points[i].Value, 6);
                        Assert.Equal("linear", importedTrack.Points[i].Interpolation);
                    }
                }
            }
        }
        finally { directory.Delete(recursive: true); }
    }
}

using Prometheus.Core.Model;
using Prometheus.Core.Primitives;
using Prometheus.Core.Storage;
using Prometheus.Core.Timeline;

namespace Prometheus.UnitTests;

public sealed class PremiereXmlExportTests
{
    [Fact]
    public void RoundTripKeepsFrameCutsLinksStereoAndCaptionSidecar()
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
            var picture = new StreamInfo { Id = "picture", Kind = "video", Duration = Rational.Time(15), NominalFps = sequence.Fps };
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
                sequence.LinkGroups.Add(new LinkGroup { ClipIds = [left.Id, right.Id] });
            }
            sequence.Markers.Add(new SequenceMarker { Name = "Marca precisa", Time = new Rational(50 * 1001, 30000) });
            SubtitleTrack.Add(project, "Línea ágil\nSegunda línea", 1.25, 1.5);
            var exported = PremiereXmlExport.Create(project, null);
            Assert.Empty(exported.Warnings);
            Assert.Contains("00:00:01,250 --> 00:00:02,750\r\nLínea ágil\r\nSegunda línea", exported.Subtitles);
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
            }
        }
        finally { directory.Delete(recursive: true); }
    }
}

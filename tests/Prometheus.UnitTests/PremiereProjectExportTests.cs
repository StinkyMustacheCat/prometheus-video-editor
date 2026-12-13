using System.IO.Compression;
using System.Xml.Linq;
using Prometheus.Core.Model;
using Prometheus.Core.Primitives;
using Prometheus.Core.Storage;

namespace Prometheus.UnitTests;

public sealed class PremiereProjectExportTests
{
    [Fact]
    public void NativeProjectRetainsCutsTracksMarkersAndStereoLinks()
    {
        var directory = Directory.CreateTempSubdirectory("premiere-project-export-");
        try
        {
            var project = ProjectStore.CreateNew("Intercambio");
            var montage = project.ActiveSequence!;
            montage.Name = "Montaje principal";
            montage.Width = 1280;
            montage.Height = 720;
            montage.Fps = new Rational(30000, 1001);
            project.Sequences.Add(new Sequence { Name = "Segundo montaje" });
            var video = montage.Tracks.First(track => track.Kind == "video");
            var audio = montage.Tracks.First(track => track.Kind == "audio");
            video.Name = "Imagen principal";
            audio.Name = "Sonido vinculado";
            video.Locked = true;
            var mediaPath = Path.Combine(directory.FullName, "Medios # estéreo.mp4");
            File.WriteAllBytes(mediaPath, [1]);
            var picture = new StreamInfo { Id = "v", Kind = "video", Width = 1920, Height = 1080, Duration = new Rational(10, 1) };
            var sound = new StreamInfo { Id = "a", Kind = "audio", Channels = 2, SampleRate = 48000, Duration = new Rational(10, 1) };
            var asset = new Asset { Id = "source", Name = "Fuente",
                Source = new MediaSource { Kind = "local", Uri = mediaPath },
                Representations = [new MediaRepresentation { Locator = new Locator(Path.GetFileName(mediaPath), relative: true) }],
                Streams = [picture, sound] };
            project.Assets.Add(asset);
            foreach (var frame in new[] { 0, 20 })
            {
                var clips = new[] { (video, picture), (audio, sound) }.Select(pair => new Clip
                {
                    TrackId = pair.Item1.Id, StreamId = pair.Item2.Id, AssetId = asset.Id, Name = "Toma " + frame,
                    TimelineStart = new Rational(frame, 1) / montage.Fps, Duration = new Rational(20, 1) / montage.Fps,
                    SourceIn = new Rational(frame + 10, 1) / montage.Fps, Enabled = frame == 0
                }).ToArray();
                montage.Clips.AddRange(clips);
                montage.LinkGroups.Add(new LinkGroup { ClipIds = clips.Select(clip => clip.Id).ToList() });
            }
            montage.Markers.Add(new SequenceMarker { Name = "Revisión estéreo", Time = montage.Clips.Last().TimelineStart });

            var path = Path.Combine(directory.FullName, "Intercambio.prproj");
            var warnings = PremiereProjectExport.Write(project, Path.Combine(directory.FullName, "Original.pthproj"), path);
            Assert.Single(warnings);
            var document = PremiereProjectDocument.Read(path);
            Assert.Equal(["Montaje principal"], document.SequenceNames);
            var import = document.ConvertSequence(0);
            Assert.Empty(import.Warnings);
            var restored = import.Project.ActiveSequence!;
            Assert.Equal(montage.Fps, restored.Fps);
            Assert.Equal((1280, 720), (restored.Width, restored.Height));
            Assert.Contains(restored.Tracks, track => track.Name == video.Name && track.Locked);
            Assert.Contains(restored.Tracks, track => track.Name == audio.Name && track.Kind == "audio");
            Assert.Equal(2, restored.LinkGroups.Count);
            Assert.All(restored.LinkGroups, group =>
            {
                var pair = group.ClipIds.Select(id => restored.Clips.Single(clip => clip.Id == id)).ToArray();
                Assert.Equal(2, pair.Length);
                Assert.Equal(pair[0].TimelineStart, pair[1].TimelineStart);
                Assert.Equal(pair[0].SourceIn, pair[1].SourceIn);
            });
            Assert.Equal(montage.Clips.Select(Timing).Order(), restored.Clips.Select(Timing).Order());
            Assert.Equal((montage.Markers[0].Name, montage.Markers[0].Time), (restored.Markers[0].Name, restored.Markers[0].Time));
            var importedAsset = Assert.Single(import.Project.Assets);
            Assert.Equal(mediaPath, importedAsset.EffectiveLocator?.Path);
            Assert.Equal(2, Assert.Single(importedAsset.Streams, stream => stream.Kind == "audio").Channels);
            Assert.All(restored.Clips.Where(clip => clip.TrackId == restored.Tracks.Single(track => track.Name == audio.Name).Id),
                clip => Assert.Equal(AudioChannelRouting.Original(2), clip.AudioChannelRouting));

            using var file = File.OpenRead(path);
            using var gzip = new GZipStream(file, CompressionMode.Decompress);
            var root = XDocument.Load(gzip).Root!;
            Assert.Equal(2, root.Elements("VideoClip").Count(clip => clip.Element("ScaleToFramePolicy")?.Value == "1"));
            AssertReferences("ObjectID", "ObjectRef");
            AssertReferences("ObjectUID", "ObjectURef");

            void AssertReferences(string definition, string reference)
            {
                var definitions = root.Elements().Attributes(definition).Select(id => id.Value).ToArray();
                var unique = definitions.ToHashSet();
                Assert.Equal(definitions.Length, unique.Count);
                Assert.All(root.Descendants().Attributes(reference), id => Assert.Contains(id.Value, unique));
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void UnsupportedOnlyMontageDoesNotReplaceOutput()
    {
        var directory = Directory.CreateTempSubdirectory("premiere-project-export-");
        try
        {
            var path = Path.Combine(directory.FullName, "Conservar.prproj");
            File.WriteAllText(path, "Anterior");
            var project = ProjectStore.CreateNew("Proyecto");
            var montage = project.ActiveSequence!;
            montage.Clips.Add(new Clip { TrackId = montage.Tracks.First(track => track.Kind == "video").Id, Name = "Título" });

            Assert.Throws<InvalidDataException>(() => PremiereProjectExport.Write(project, null, path));
            Assert.Equal("Anterior", File.ReadAllText(path));
            Assert.Single(directory.GetFiles());
        }
        finally { directory.Delete(recursive: true); }
    }

    private static (string, double, double, double, bool) Timing(Clip clip) =>
        (clip.Name, clip.TimelineStart.Seconds, clip.SourceIn.Seconds, clip.Duration.Seconds, clip.Enabled);
}

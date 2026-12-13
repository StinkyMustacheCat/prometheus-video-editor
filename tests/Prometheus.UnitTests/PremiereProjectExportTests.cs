using System.IO.Compression;
using System.Xml.Linq;
using Prometheus.Core.Model;
using Prometheus.Core.Primitives;
using Prometheus.Core.Storage;
using Prometheus.Core.Timeline;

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
    public void NativeProjectKeepsFixedAdjustmentsAndLinearKeysOnTrimmedMedia()
    {
        var directory = Directory.CreateTempSubdirectory("premiere-native-adjustments-");
        try
        {
            var path = Path.Combine(directory.FullName, "Clip.mp4");
            File.WriteAllBytes(path, [1]);
            var project = ProjectStore.CreateNew("Parámetros");
            var montage = project.ActiveSequence!;
            montage.Width = 1280;
            montage.Height = 720;
            var video = new StreamInfo { Id = "v", Kind = "video", Width = 640, Height = 360, Duration = Rational.Time(12) };
            var audio = new StreamInfo { Id = "a", Kind = "audio", Channels = 2, Duration = Rational.Time(12) };
            project.Assets.Add(new Asset { Id = "media", Source = new MediaSource { Uri = path }, Streams = [video, audio] });
            var picture = new Clip { Name = "Imagen", AssetId = "media", StreamId = video.Id,
                TrackId = montage.Tracks.First(t => t.Kind == "video").Id, TimelineStart = Rational.Time(4),
                Duration = Rational.Time(3), SourceIn = Rational.Time(2) };
            picture.Visual.PositionX = -.12;
            picture.Visual.PositionY = .1;
            picture.Visual.ScaleX = .82;
            picture.Visual.ScaleY = .9;
            picture.Visual.AnchorX = .3;
            picture.Visual.AnchorY = .7;
            picture.Visual.Opacity = .75;
            picture.Visual.RotationDegrees = 15;
            var sound = new Clip { Name = "Audio", AssetId = "media", StreamId = audio.Id,
                TrackId = montage.Tracks.First(t => t.Kind == "audio").Id, GainDb = -9,
                TimelineStart = picture.TimelineStart, Duration = picture.Duration, SourceIn = picture.SourceIn };
            montage.Clips.AddRange([picture, sound]);
            montage.LinkGroups.Add(new LinkGroup { ClipIds = [picture.Id, sound.Id] });
            foreach (var (target, from, to) in new[] { ("visual.position_x", -.12, .15), ("visual.position_y", .1, -.09),
                         ("visual.scale_x", .82, .6), ("visual.scale_y", .9, 1.1), ("visual.rotation", 15d, 36d),
                         ("visual.opacity", .75, .25) })
            {
                KeyframeAnimation.Set(picture, target, 4, from);
                KeyframeAnimation.Set(picture, target, 5.5, to);
            }

            var destination = Path.Combine(directory.FullName, "Parámetros.prproj");
            Assert.Empty(PremiereProjectExport.Write(project, null, destination));
            var converted = PremiereProjectDocument.Read(destination).ConvertSequence(0);
            Assert.Empty(converted.Warnings);
            var restored = converted.Project.ActiveSequence!.Clips.Single(c => c.Name == "Imagen");
            Assert.Equal(.3, restored.Visual.AnchorX, 6);
            Assert.Equal(.7, restored.Visual.AnchorY, 6);
            Assert.Equal(.82, restored.Visual.ScaleX, 6);
            Assert.Equal(.9, restored.Visual.ScaleY, 6);
            Assert.Equal(-9, converted.Project.ActiveSequence.Clips.Single(c => c.Name == "Audio").GainDb, 6);
            Assert.Equal(2, Assert.Single(converted.Project.ActiveSequence.LinkGroups).ClipIds.Count);
            foreach (var original in picture.KeyframeTracks)
            {
                var keys = KeyframeAnimation.Find(restored, original.Target)!;
                Assert.Equal([0, 1.5], keys.Points.Select(key => key.TimeSeconds));
                Assert.All(keys.Points, key => Assert.Equal("linear", key.Interpolation));
                Assert.Equal(KeyframeAnimation.Evaluate(picture, original.Target, 5, 0),
                    KeyframeAnimation.Evaluate(restored, original.Target, 5, 0), 7);
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void SelectedMontagesShareMediaAndKeepSeparateEditableNestedPlacements()
    {
        var directory = Directory.CreateTempSubdirectory("premiere-project-nested-export-");
        try
        {
            var project = ProjectStore.CreateNew("Intercambio");
            var root = project.ActiveSequence!;
            root.Name = "Principal";
            root.Width = 1280;
            root.Height = 720;
            var path = Path.Combine(directory.FullName, "Compartido.mp4");
            File.WriteAllBytes(path, [1]);
            var asset = new Asset { Id = "file", Name = "Compartido", Source = new MediaSource { Uri = path },
                Streams = [new StreamInfo { Id = "v", Kind = "video", Duration = Rational.Time(20) },
                    new StreamInfo { Id = "a", Kind = "audio", Duration = Rational.Time(20), Channels = 2, SampleRate = 48000 }] };
            project.Assets.Add(asset);
            for (var i = 0; i < 2; i++)
            {
                var clips = AddPair(root, i * 5, 4 + i, "Contenido " + i);
                if (i == 0)
                    NestedMediaOperations.Create(project, clips.Select(clip => clip.Id), "Otro nivel");
                var outer = NestedMediaOperations.Create(project, root.Clips.Where(clip => clip.TimelineStart == Rational.Time(i * 5))
                    .Select(clip => clip.Id), "Cápsula");
                var video = root.Clips.Single(clip => clip.Id == outer);
                var sound = NestedMediaOperations.Companion(root, video)!;
                video.SourceIn = sound.SourceIn = Rational.Time(i);
                video.Duration = sound.Duration = Rational.Time(2);
            }

            // Two appearances can still share the Prometheus asset after trims or copies.
            var nestedPictures = root.Clips.Where(clip => clip.NestedRole == "video").OrderBy(clip => clip.TimelineStart).ToArray();
            var firstSound = NestedMediaOperations.Companion(root, nestedPictures[0])!;
            var secondSound = NestedMediaOperations.Companion(root, nestedPictures[1])!;
            nestedPictures[1].AssetId = secondSound.AssetId = nestedPictures[0].AssetId;
            nestedPictures[1].StreamId = nestedPictures[0].StreamId;
            secondSound.StreamId = firstSound.StreamId;

            var alternate = SequenceOperations.Create(project, "Otra secuencia");
            alternate.Width = 1920;
            alternate.Height = 1080;
            alternate.Fps = new Rational(25, 1);
            alternate.MixSampleRate = 44100;
            AddPair(alternate, 0, 1, "Alterno");
            alternate.Markers.Add(new SequenceMarker { Name = "Alterno a un segundo", Time = Rational.One });
            SequenceOperations.Create(project, "Fuera de la selección");

            var destination = Path.Combine(directory.FullName, "Intercambio.prproj");
            Assert.Empty(PremiereProjectExport.Write(project, null, destination, [0, 1]));
            var document = PremiereProjectDocument.Read(destination);
            var choices = document.ImportChoices;
            Assert.Equal(["Principal", "Otra secuencia"], choices.Where(choice => choice.UsedBy.Count == 0).Select(choice => choice.Name));
            Assert.Equal(3, choices.Count(choice => choice.UsedBy.Count > 0));
            Assert.Equal(2, choices.Count(choice => choice.UsedBy.SequenceEqual(["Principal"])));
            var output = document.ConvertSequences([0, 1]);
            Assert.Empty(output.Warnings);
            var result = output.Project;
            var imported = result.Sequences[0];
            var other = result.Sequences[1];
            Assert.Equal((1280, 720), (imported.Width, imported.Height));
            Assert.Equal((1920, 1080, alternate.Fps, 44100), (other.Width, other.Height, other.Fps, other.MixSampleRate));
            Assert.Equal(alternate.Markers[0].Name, Assert.Single(other.Markers).Name);
            Assert.Single(result.Assets, item => item.Source.Kind == "local");
            var visuals = imported.Clips.Where(clip => clip.NestedRole == "video").OrderBy(clip => clip.TimelineStart).ToArray();
            Assert.Equal(2, visuals.Length);
            Assert.NotEqual(visuals[0].AssetId, visuals[1].AssetId);
            Assert.Equal([Rational.Zero, Rational.One], visuals.Select(clip => clip.SourceIn));
            Assert.Equal(2, imported.LinkGroups.Count);
            Assert.All(visuals, clip =>
            {
                var companion = NestedMediaOperations.Companion(imported, clip);
                Assert.NotNull(companion);
                Assert.Equal(clip.SourceIn, companion.SourceIn);
                Assert.Equal(clip.Duration, companion.Duration);
            });
            var deeper = Assert.Single(visuals[0].NestedContent!.Clips, clip => clip.NestedRole == "video");
            Assert.All(deeper.NestedContent!.Clips, clip => Assert.Equal("Contenido 0", clip.Name));
            Assert.All(visuals[1].NestedContent!.Clips, clip => Assert.Equal("Contenido 1", clip.Name));

            Clip[] AddPair(Sequence sequence, int start, int sourceIn, string name)
            {
                var pair = asset.Streams.Select(stream => new Clip { Name = name, AssetId = asset.Id, StreamId = stream.Id,
                    TrackId = sequence.Tracks.First(track => track.Kind == stream.Kind).Id,
                    TimelineStart = Rational.Time(start), SourceIn = Rational.Time(sourceIn), Duration = Rational.Time(3) }).ToArray();
                sequence.Clips.AddRange(pair);
                sequence.LinkGroups.Add(new LinkGroup { ClipIds = pair.Select(clip => clip.Id).ToList() });
                return pair;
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

using Prometheus.Client.Services;
using Prometheus.Core.Model;
using Prometheus.Core.Primitives;
using Prometheus.Core.Storage;
using Prometheus.Core.Timeline;

namespace Prometheus.UnitTests;

public sealed class PremiereDeliveryTests
{
    [Fact]
    public async Task MixedDeliveryKeepsARealDissolveAndRendersOtherTransitionsWithSeparateXmlAndSrt()
    {
        var root = Directory.CreateTempSubdirectory("premiere-delivery-");
        try
        {
            var input = Path.Combine(root.FullName, "Fuente.mp4");
            File.WriteAllBytes(input, [1]);
            var project = ProjectStore.CreateNew();
            var montage = project.ActiveSequence!;
            montage.Name = "Principal";
            montage.Fps = new Rational(30, 1);
            var stream = new StreamInfo { Id = "v", Kind = "video", Duration = Rational.Time(20) };
            var sound = new StreamInfo { Id = "a", Kind = "audio", Channels = 2, SampleRate = 48000, Duration = Rational.Time(20) };
            project.Assets.Add(new Asset { Id = "media", Name = "Fuente", Source = new MediaSource { Uri = input }, Streams = [stream, sound] });
            var track = montage.Tracks.First(lane => lane.Kind == "video");
            var audio = montage.Tracks.First(lane => lane.Kind == "audio");
            for (var i = 0; i < 3; i++)
            {
                var pair = new[] { track, audio }.Select(lane => new Clip { Name = $"Toma {i}", AssetId = "media",
                    StreamId = lane == track ? stream.Id : sound.Id, TrackId = lane.Id,
                    TimelineStart = Rational.Time(i * 2), Duration = Rational.Time(2), SourceIn = Rational.Time(1 + i * 3) }).ToArray();
                montage.Clips.AddRange(pair);
                montage.LinkGroups.Add(new LinkGroup { ClipIds = pair.Select(clip => clip.Id).ToList() });
            }
            var firstThree = montage.Clips.Where(clip => clip.TrackId == track.Id).ToArray();
            VideoTransitionOperations.Apply(project, firstThree[0].Id, firstThree[1].Id, VideoTransitionOperations.Dissolve, 11);
            VideoTransitionOperations.Apply(project, firstThree[1].Id, firstThree[2].Id, VideoTransitionOperations.DipBlack, 12);
            SubtitleTrack.Add(project, "Primera línea", 0, 1);
            var alternate = SequenceOperations.Duplicate(project, montage.Id);
            alternate.Name = "Otro/montaje";
            alternate.VideoTransitions.Clear();
            project.ActiveSequenceId = montage.Id;
            var destination = Path.Combine(root.FullName, "Entrega.xml");
            var formats = new List<ExportFormat>();

            var outcome = await PremiereDeliveryService.WriteAsync(project, null, destination, [0, 1],
                new(PremiereTransitionDelivery.KeepAndRender, false, false, true, true), null, default,
                (exchange, path, options, folder) => PremiereRenderService.PrepareAsync(exchange, path, options, null, default,
                    (_, file, format, _) =>
                    {
                        formats.Add(format);
                        File.WriteAllBytes(file, [1]);
                        return Task.CompletedTask;
                    }, folder));

            Assert.Equal([ExportFormat.ProRes422], formats);
            Assert.Equal(2, outcome.Projects.Count);
            Assert.Equal(2, outcome.Subtitles.Count);
            Assert.All(outcome.Subtitles, path => Assert.Contains("Primera línea", File.ReadAllText(path)));
            var restored = PremiereXmlDocument.Read(destination).ConvertSequence(0);
            var delivered = restored.Project.ActiveSequence!;
            Assert.Equal(11, Assert.Single(delivered.VideoTransitions).DurationFrames);
            Assert.Contains(delivered.Clips, clip => clip.Name.Contains("Transición de video"));
            Assert.All(restored.Project.Assets, asset =>
            {
                Assert.StartsWith(outcome.MediaFolder!, asset.EffectiveLocator!.Path);
                Assert.True(File.Exists(asset.EffectiveLocator.Path));
            });
            var graph = System.Xml.Linq.XDocument.Load(destination);
            var pictureIndexes = graph.Descendants("clipitem").Where(node => node.Element("name")?.Value.StartsWith("Toma") == true &&
                node.Element("sourcetrack") == null).Select(node => node.Elements("link")
                    .Single(link => link.Element("mediatype")?.Value == "video").Element("clipindex")!.Value);
            Assert.Equal(["1", "3", "4"], pictureIndexes);
            Assert.Equal(3, delivered.LinkGroups.Count);
            Assert.Equal(firstThree.Select(clip => clip.SourceIn), delivered.Clips.Where(clip => clip.Name.StartsWith("Toma") &&
                    delivered.Tracks.Single(lane => lane.Id == clip.TrackId).Kind == "video")
                .OrderBy(clip => clip.TimelineStart).Select(clip => clip.SourceIn));
            Assert.Equal(2, montage.VideoTransitions.Count);
            Assert.Equal(input, project.Assets[0].EffectiveLocator!.Path);

            var native = Path.Combine(root.FullName, "Entrega.prproj");
            await PremiereDeliveryService.WriteAsync(project, null, native, [0],
                new(PremiereTransitionDelivery.Keep, false, false, false, false), null, default);
            Assert.Equal(11, Assert.Single(PremiereProjectDocument.Read(native).ConvertSequence(0).Project.ActiveSequence!.VideoTransitions)
                .DurationFrames);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task DeliveryWithoutOverwritePreservesAFileCreatedDuringRender()
    {
        var root = Directory.CreateTempSubdirectory("premiere-delivery-collision-");
        try
        {
            var destination = Path.Combine(root.FullName, "Entrega.xml");
            var project = ProjectStore.CreateNew();
            await Assert.ThrowsAsync<IOException>(() => PremiereDeliveryService.WriteAsync(project, null, destination, [0],
                new(PremiereTransitionDelivery.Render, true, false, false, false), null, default,
                (_, _, _, folder) =>
                {
                    Directory.CreateDirectory(folder);
                    File.WriteAllBytes(Path.Combine(folder, "render.mov"), [1]);
                    File.WriteAllText(destination, "Otra entrega");
                    return Task.FromResult<IReadOnlyList<string>>([]);
                }, overwrite: false));

            Assert.Equal("Otra entrega", File.ReadAllText(destination));
            Assert.Equal([destination], Directory.GetFileSystemEntries(root.FullName));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task FailedPreparationKeepsPriorDeliveryAndRemovesOwnedFiles()
    {
        var root = Directory.CreateTempSubdirectory("premiere-delivery-failed-");
        try
        {
            var destination = Path.Combine(root.FullName, "Entrega.xml");
            File.WriteAllText(destination, "Entrega anterior");
            var existing = Directory.CreateDirectory(Path.Combine(root.FullName, "Entrega - medios"));
            File.WriteAllText(Path.Combine(existing.FullName, "previo.txt"), "conservar");
            var project = ProjectStore.CreateNew();
            await Assert.ThrowsAsync<IOException>(() => PremiereDeliveryService.WriteAsync(project, null, destination, [0],
                new(PremiereTransitionDelivery.Render, true, false, false, false), null, default,
                (_, _, _, folder) =>
                {
                    Directory.CreateDirectory(folder);
                    File.WriteAllBytes(Path.Combine(folder, "incompleto.mov"), [1]);
                    throw new IOException("Render interrumpido");
                }));
            Assert.Equal("Entrega anterior", File.ReadAllText(destination));
            Assert.Equal([existing.FullName], Directory.GetDirectories(root.FullName));
            Assert.Single(existing.GetFiles());
        }
        finally { root.Delete(recursive: true); }
    }
}

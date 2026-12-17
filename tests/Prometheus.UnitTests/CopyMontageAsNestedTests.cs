using System.Text.Json;
using Prometheus.Core.Model;
using Prometheus.Core.Primitives;
using Prometheus.Core.Storage;
using Prometheus.Core.Timeline;

namespace Prometheus.UnitTests;

public sealed class CopyMontageAsNestedTests
{
    [Fact]
    public void CopyReusesMediaAndOwnsItsCutsMarkersAndExistingCapsules()
    {
        var folder = Directory.CreateTempSubdirectory("premiere-copy-montage-");
        try
        {
            var file = Path.Combine(folder.FullName, "Fuente.mp4");
            File.WriteAllBytes(file, [1]);
            var project = ProjectStore.CreateNew();
            var source = project.ActiveSequence!;
            source.Name = "Montaje original";
            source.Width = 960;
            source.Height = 540;
            source.Fps = new Rational(30, 1);
            source.Markers.Add(new SequenceMarker { Name = "Marcador de origen", Time = Rational.Time(1.5) });
            var streams = new[] { new StreamInfo { Id = "v", Kind = "video", Duration = Rational.Time(10) },
                new StreamInfo { Id = "a", Kind = "audio", Channels = 2, Duration = Rational.Time(10) } };
            project.Assets.Add(new Asset { Id = "media", Name = "Fuente", Source = new MediaSource { Uri = file }, Streams = [.. streams] });
            var pair = Place(1, "Original dentro del anidado");
            var nestedId = NestedMediaOperations.Create(project, pair.Select(clip => clip.Id), "Anidado de origen");
            var nested = source.Clips.Single(clip => clip.Id == nestedId);
            Place(4, "Corte de origen");
            var before = JsonSerializer.Serialize(source);

            var copyId = NestedMediaOperations.CopySequenceAsNested(project, source.Id, "Edición independiente");
            var destination = project.ActiveSequence!;
            Assert.NotEqual(source.Id, destination.Id);
            Assert.Equal((source.Width, source.Height, source.Fps), (destination.Width, destination.Height, destination.Fps));
            Assert.Equal(2, Assert.Single(destination.LinkGroups).ClipIds.Count);
            var copy = destination.Clips.Single(clip => clip.Id == copyId);
            Assert.Equal(Rational.Zero, copy.TimelineStart);
            Assert.Equal(Rational.Time(5), copy.Duration);
            var body = copy.NestedContent!;
            Assert.Equal(Rational.Time(1), body.Clips.Min(clip => clip.TimelineStart));
            Assert.NotSame(source.Markers, body.Markers);
            Assert.Equal("Marcador de origen", Assert.Single(body.Markers).Name);
            Assert.Single(project.Assets, asset => asset.Source.Kind == "local");
            Assert.All(body.Clips.Where(clip => clip.Name == "Corte de origen"), clip =>
            {
                Assert.Equal("media", clip.AssetId);
                Assert.DoesNotContain(source.Clips, original => original.Id == clip.Id);
            });
            var embedded = body.Clips.Single(clip => clip.NestedRole == "video");
            Assert.NotEqual(nested.AssetId, embedded.AssetId);
            var leaf = embedded.NestedContent!.Clips.Single(clip => clip.StreamId == "v");
            NestedMediaOperations.UpdateChild(project, copy.Id, leaf.Id, 0, .75, leaf.TrackId);
            Assert.Equal(Rational.Time(.75), NestedMediaOperations.FindChild(project, copy.Id, leaf.Id)!.Value.Child.Duration);
            Assert.Equal(before, JsonSerializer.Serialize(source));
            Assert.Equal(Rational.One, project.Assets.Single(asset => asset.Id == nested.AssetId).RecommendedDuration);

            var output = Path.Combine(folder.FullName, "Edición.prproj");
            Assert.Empty(PremiereProjectExport.Write(project, null, output, [1]));
            var document = PremiereProjectDocument.Read(output);
            Assert.Contains(document.ImportChoices, choice => choice.Name.StartsWith("Edición independiente") && choice.UsedBy.Count == 1);
            var restored = document.ConvertSequence(0).Project.ActiveSequence!;
            Assert.Equal("Marcador de origen", Assert.Single(restored.Clips.Single(clip => clip.NestedRole == "video").NestedContent!.Markers).Name);

            var existingStart = copy.TimelineStart;
            var otherId = NestedMediaOperations.CopySequenceAsNested(project, source.Id, "Otra aparición", destination.Id, Rational.Time(2));
            var other = destination.Clips.Single(clip => clip.Id == otherId);
            Assert.Equal(Rational.Time(2), other.TimelineStart);
            Assert.Equal(existingStart, copy.TimelineStart);
            Assert.True(destination.Tracks.Single(track => track.Id == other.TrackId).Order >
                destination.Tracks.Single(track => track.Id == copy.TrackId).Order);
            Assert.Equal(before, JsonSerializer.Serialize(source));

            Clip[] Place(int start, string name)
            {
                var clips = streams.Select(stream => new Clip { Name = name, AssetId = "media", StreamId = stream.Id,
                    TrackId = source.Tracks.First(track => track.Kind == stream.Kind).Id,
                    TimelineStart = Rational.Time(start), Duration = Rational.One }).ToArray();
                source.Clips.AddRange(clips);
                source.LinkGroups.Add(new LinkGroup { ClipIds = clips.Select(clip => clip.Id).ToList() });
                return clips;
            }
        }
        finally { folder.Delete(recursive: true); }
    }
}

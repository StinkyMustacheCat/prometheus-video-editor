using Prometheus.Client.Services;
using Prometheus.Core.Model;
using Prometheus.Core.Primitives;
using Prometheus.Core.Storage;
using Prometheus.Core.Undo;

namespace Prometheus.UnitTests;

public sealed class FolderMediaRelinkTests
{
    [Fact]
    public async Task ALocatedFileRecoversSiblingsAndTheEntireBatchCanBeUndone()
    {
        using var fixture = new Fixture();
        var project = ProjectStore.CreateNew();
        var sequence = project.ActiveSequence!;
        var audio = sequence.Tracks.First(track => track.Kind == "audio");
        var web = Add("id-web", "Camara A", "ancla.wav", true);
        var first = Add("id-a", "Camara A", "toma.wav");
        var second = Add("id-b", "Camara B", "toma.wav");
        var ambiguous = Add("id-c", "Otra carpeta", "entrevista.wav");
        var anchorPath = fixture.Wave("Camara A", "renombrada.wav");
        var firstPath = fixture.Wave("Camara A", "toma.wav");
        var secondPath = fixture.Wave("Camara B", "toma.wav", amplitude: 875);
        var confirmed = fixture.Wave("Alternativa 1", "entrevista.wav");
        fixture.Wave("Alternativa 2", "entrevista.wav", amplitude: 400);

        var missing = FolderMediaRelink.Missing(project, fixture.ProjectPath);
        var anchor = await FolderMediaRelink.PickAsync(project, ById(missing, web.Id), anchorPath);
        var scope = FolderMediaRelink.FromAnchor(anchor.OldPath!, anchor.File!.Path);
        Assert.Equal(fixture.NewRoot, scope.New);
        var rows = await FolderMediaRelink.SearchAsync(project,
            missing.Where(item => item.Asset.Id != web.Id).Prepend(anchor).ToArray(), scope);
        Assert.Equal(firstPath, ById(rows, first.Id).File!.Path);
        Assert.Equal(secondPath, ById(rows, second.Id).File!.Path);
        Assert.Null(ById(rows, ambiguous.Id).File);
        Assert.Contains("2 coincidencias", ById(rows, ambiguous.Id).Problem);
        Assert.All(missing, item => Assert.Equal(item.OldPath, ProjectMediaRecovery.RecordedPath(item.Asset, fixture.ProjectPath)));

        var manual = await FolderMediaRelink.PickAsync(project, ById(rows, ambiguous.Id), confirmed);
        var ready = rows.Where(item => item.Asset.Id != ambiguous.Id).Append(manual).ToArray();
        var history = new UndoRedoManager(project);
        history.Commit(candidate => Assert.Equal(4, FolderMediaRelink.Apply(candidate, fixture.ProjectPath, ready)),
            "Reconectar carpeta");
        Assert.Equal(anchorPath, history.CurrentProject.Assets.Single(a => a.Id == web.Id).EffectiveLocator!.Path);
        Assert.Equal("https://example.test/entrevista", history.CurrentProject.Assets.Single(a => a.Id == web.Id).Source.Uri);
        Assert.Equal(sequence.Clips.Select(clip => (clip.Id, clip.AssetId, clip.StreamId, clip.SourceIn, clip.Duration)),
            history.CurrentProject.ActiveSequence!.Clips.Select(clip => (clip.Id, clip.AssetId, clip.StreamId, clip.SourceIn, clip.Duration)));
        history.Undo();
        Assert.Equal(4, FolderMediaRelink.Missing(history.CurrentProject, fixture.ProjectPath).Length);

        Asset Add(string id, string folder, string name, bool isWeb = false)
        {
            var asset = fixture.MissingAsset(id, folder, name, isWeb);
            project.Assets.Add(asset);
            sequence.Clips.Add(new Clip { AssetId = asset.Id, TrackId = audio.Id, StreamId = asset.Streams[0].Id,
                TimelineStart = Rational.Time(sequence.Clips.Count * 2), SourceIn = Rational.Time(.25), Duration = Rational.One });
            return asset;
        }
    }

    [Fact]
    public async Task FolderReviewDoesNotReuseOneFileForTwoSourcesOrCommitAStaleBatch()
    {
        using var fixture = new Fixture();
        var project = ProjectStore.CreateNew();
        project.Assets.AddRange([fixture.MissingAsset("a", "Camara A", "toma.wav"),
            fixture.MissingAsset("b", "Camara B", "toma.wav"), fixture.MissingAsset("x", "Voces", "narracion.wav")]);
        fixture.Wave("Camara A", "toma.wav");
        var changed = fixture.Wave("Voces", "narracion.wav");
        var missing = FolderMediaRelink.Missing(project, fixture.ProjectPath);
        var scope = FolderMediaRelink.ForFolder(missing, fixture.NewRoot);
        var items = await FolderMediaRelink.SearchAsync(project, missing, scope);
        Assert.NotNull(ById(items, "a").File);
        Assert.Null(ById(items, "b").File);
        Assert.Contains("otro medio", ById(items, "b").Problem);
        Assert.NotNull(ById(items, "x").File);
        File.AppendAllText(changed, "editado");
        Assert.Throws<IOException>(() => FolderMediaRelink.Apply(project, fixture.ProjectPath, items));
        Assert.Equal(3, FolderMediaRelink.Missing(project, fixture.ProjectPath).Length);
    }

    private static FolderMediaRelink.Item ById(IEnumerable<FolderMediaRelink.Item> items, string id) =>
        items.Single(item => item.Asset.Id == id);

    private sealed class Fixture : IDisposable
    {
        private const int Samples = 16000;
        private readonly string _root = Directory.CreateTempSubdirectory("prom-relink-").FullName;
        internal string ProjectPath => Path.Combine(_root, "Prueba.pthproj");
        internal string NewRoot => Path.Combine(_root, "Nueva carpeta");

        internal Asset MissingAsset(string id, string folder, string name, bool web = false)
        {
            var path = Path.Combine(_root, "Anterior", folder, name);
            var relative = Path.GetRelativePath(_root, path);
            return new Asset { Id = id, Name = name, Source = new MediaSource
                { Kind = web ? "web" : "local", Uri = web ? "https://example.test/entrevista" : relative, Relative = !web },
                Representations = [new MediaRepresentation { Role = web ? "final" : "original",
                    Locator = new Locator(relative, relative: true), SizeBytes = 44 + 2 * Samples }],
                Streams = [new StreamInfo { Id = id + "-pcm", Kind = "audio", Channels = 1, SampleRate = 8000,
                    Duration = Rational.Time(2) }] };
        }

        internal string Wave(string folder, string name, short amplitude = 500)
        {
            var destination = Path.Combine(NewRoot, folder);
            Directory.CreateDirectory(destination);
            var path = Path.Combine(destination, name);
            using var writer = new BinaryWriter(File.Create(path));
            writer.Write("RIFF"u8);
            writer.Write(36 + Samples * 2);
            writer.Write("WAVEfmt "u8);
            writer.Write(16);
            writer.Write((short)1);
            writer.Write((short)1);
            writer.Write(8000);
            writer.Write(16000);
            writer.Write((short)2);
            writer.Write((short)16);
            writer.Write("data"u8);
            writer.Write(Samples * 2);
            for (var i = 0; i < Samples; i++) writer.Write((short)(i % 16 < 8 ? amplitude : -amplitude));
            return path;
        }

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }
}


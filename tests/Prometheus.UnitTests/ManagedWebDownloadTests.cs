using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Prometheus.Client.Services;
using Prometheus.Core.Model;
using Prometheus.Core.Storage;
using Xunit;

namespace Prometheus.UnitTests;

public sealed class ManagedWebDownloadTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("Prometheus-web-release-");

    [Fact]
    public async Task ReleasePreservesLocatorAndOnlyRestoresIdenticalBytes()
    {
        var (project, asset, original, path) = Fixture();
        var receipt = ManagedWebDownload.For(project.Id, asset, asset.Representations[0], original)!;
        await ManagedWebDownload.ReleaseAsync(path, receipt, CancellationToken.None);

        var released = ManagedWebDownload.Read(path)!;
        Assert.NotNull(released.ReleasedHash);
        Assert.False(File.Exists(path));
        Assert.Equal(path, asset.EffectiveLocator!.Path);
        Assert.True(ManagedWebDownload.IsReleased(project.Id, asset, path));
        var staged = Path.Combine(Path.GetDirectoryName(path)!, "restore.mp4");
        File.WriteAllBytes(staged, [4, 3, 2, 1]);
        await Assert.ThrowsAsync<ManagedWebDownload.SourceChangedException>(() =>
            ManagedWebDownload.RestoreAsync(staged, path, released, CancellationToken.None));
        Assert.False(File.Exists(path));

        File.WriteAllBytes(staged, [1, 2, 3, 4]);
        await ManagedWebDownload.RestoreAsync(staged, path, released, CancellationToken.None);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, File.ReadAllBytes(path));
        Assert.False(ManagedWebDownload.IsReleased(project.Id, asset, path));
        Assert.True(ManagedWebDownload.MatchesFile(path, ManagedWebDownload.Read(path)!));
    }

    [Fact]
    public async Task RechecksExternalAndExportProtectionAtRemoval()
    {
        var (project, asset, owner, path) = Fixture();
        var before = ManagedWebDownload.For(project.Id, asset, asset.Representations[0], owner)!;
        var snapshot = Path.Combine(_root.FullName, "Trabajos", "snapshot.json");
        Directory.CreateDirectory(Path.GetDirectoryName(snapshot)!);
        File.WriteAllText(snapshot, "{}");
        ManagedWebDownload.ProtectCheckpoint(project, snapshot);
        await Assert.ThrowsAnyAsync<IOException>(() => ManagedWebDownload.ReleaseAsync(path, before, CancellationToken.None));
        File.Delete(snapshot);
        Assert.False(ManagedWebDownload.Protected(ManagedWebDownload.Read(path)!));

        ManagedWebDownload.ProtectExternalReferences(project, Path.Combine(_root.FullName, "Copia.pthproj"));
        await Assert.ThrowsAnyAsync<IOException>(() => ManagedWebDownload.ReleaseAsync(path, before, CancellationToken.None));
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, File.ReadAllBytes(path));
    }

    private (Project Project, Asset Asset, string Owner, string Media) Fixture()
    {
        var owner = Path.Combine(_root.FullName, "Original.pthproj");
        var folder = ProjectStorage.GetWebDirectory(owner);
        Directory.CreateDirectory(folder);
        var media = Path.Combine(folder, "Sintetico.mp4");
        File.WriteAllBytes(media, [1, 2, 3, 4]);
        var project = ProjectStore.CreateNew();
        var asset = new Asset { Id = "web", Source = new MediaSource { Kind = "web", Uri = "https://example.test/media.mp4" },
            Representations = [new MediaRepresentation { Role = "final", Locator = new Locator(media) }] };
        project.Assets.Add(asset);
        Assert.True(ManagedWebDownload.Register(media, owner, project.Id, asset, "final"));
        return (project, asset, owner, media);
    }

    public void Dispose() => _root.Delete(recursive: true);
}

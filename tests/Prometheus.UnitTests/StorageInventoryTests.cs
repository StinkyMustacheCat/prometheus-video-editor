using Prometheus.Client.Services;
using Prometheus.Core.Model;
using Prometheus.Core.Storage;

namespace Prometheus.UnitTests;

public sealed class StorageInventoryTests
{
    [Fact]
    public void CleansManagedCachesWithoutDeletingReferencesOrFreshAndLockedFiles()
    {
        using var folder = new Scratch();
        var roots = folder.Roots;
        var projectPath = folder.File("Proyecto.pthproj", 10);
        var ownedMedia = folder.File("Proyecto.assets/medios/importados/original.mov", 40);
        var resource = folder.File("Proyecto.assets/recursos/mgt/imagen.png", 12);
        var recovery = folder.File("Recovery/Autoguardado.pthproj", 13);
        var export = folder.File("Entregas/video.mp4", 14);
        var linked = folder.File("Ondas/" + new string('A', 64) + ".pwf", 35);
        var wave = folder.File("Ondas/" + new string('B', 64) + ".pwf", 8);
        var changedWave = folder.File("Ondas/" + new string('C', 64) + ".pwf", 9);
        var thumb = folder.File("Miniaturas/" + new string('D', 64) + ".jpg", 15);
        var recent = folder.File("Proxies/" + new string('E', 64) + ".mov", 21);
        var oldTemp = folder.File($"Prerender/work-{Guid.NewGuid():N}.mp4", 19);
        var newTemp = folder.File($"Prerender/work-{Guid.NewGuid():N}.mp4", 22);
        File.SetCreationTimeUtc(oldTemp, DateTime.UtcNow.AddDays(-5));
        File.SetLastWriteTimeUtc(oldTemp, DateTime.UtcNow.AddDays(-5));

        var project = ProjectStore.CreateNew("Almacenamiento");
        project.Assets.Add(new Asset { Source = new MediaSource { Uri = linked } });
        project.Assets.Add(new Asset { Source = new MediaSource { Uri = ownedMedia } });
        var inventory = StorageInventory.Scan(project, projectPath, new(), [export], [], [recovery], roots, default);
        Assert.Single(inventory.Entries, item => item.Path == ownedMedia && item.Category == StorageCategory.Media);
        Assert.Single(inventory.Entries, item => item.Path == resource && item.Category == StorageCategory.Resources);
        Assert.Single(inventory.Entries, item => item.Path == linked && item.Category == StorageCategory.LinkedMedia);
        Assert.Single(inventory.Entries, item => item.Path == export && item.Category == StorageCategory.Export);
        Assert.Single(inventory.Entries, item => item.Path == recovery && item.Category == StorageCategory.Recovery);
        Assert.Contains(inventory.Entries, item => item.Path == newTemp && !item.Removable);

        File.AppendAllText(changedWave, "cambió");
        using var thumbnailInUse = File.OpenRead(thumb);
        var result = inventory.Clean(new HashSet<StorageCategory>
            { StorageCategory.Waveform, StorageCategory.Thumbnail, StorageCategory.Temporary }, roots.Prerender, default);
        Assert.Equal(2, result.Deleted);
        Assert.Equal(27, result.RemovedBytes);
        Assert.Equal(2, result.Skipped);
        Assert.False(File.Exists(oldTemp));
        Assert.False(File.Exists(wave));
        Assert.All(new[] { linked, ownedMedia, resource, projectPath, recovery, export, changedWave, newTemp, recent },
            path => Assert.True(File.Exists(path), path));
    }

    [Fact]
    public void AnExportLeaseProtectsPrerenderSegmentsUntilTheReaderFinishes()
    {
        using var folder = new Scratch();
        var key = new string('F', 64);
        var video = folder.File($"Prerender/{key}.mp4", 25);
        var metadata = folder.File($"Prerender/{key}.json", 4);
        var roots = folder.Roots;
        var inventory = StorageInventory.Scan(ProjectStore.CreateNew(), null, new(), [], [], [], roots, default);
        var selection = new HashSet<StorageCategory> { StorageCategory.SharedPrerender };
        using (var lease = PrerenderCache.TryLease(roots.Prerender, exclusive: false))
        {
            Assert.NotNull(lease);
            var blocked = inventory.Clean(selection, roots.Prerender, default);
            Assert.Equal(2, blocked.Skipped);
            Assert.Equal(0, blocked.Deleted);
            Assert.True(File.Exists(video));
            Assert.True(File.Exists(metadata));
        }

        var cleared = inventory.Clean(selection, roots.Prerender, default);
        Assert.Equal(2, cleared.Deleted);
        Assert.False(File.Exists(video));
        Assert.False(File.Exists(metadata));
    }

    private sealed class Scratch : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("prometheus-storage-");
        public StorageRoots Roots => new(PathFor("Prerender"), PathFor("Proxies"), PathFor("Ondas"), PathFor("Ondas heredadas"),
            PathFor("Miniaturas"), PathFor("Recovery"));

        public string File(string relative, int bytes)
        {
            var path = PathFor(relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            System.IO.File.WriteAllBytes(path, new byte[bytes]);
            return path;
        }

        private string PathFor(string relative) => Path.GetFullPath(Path.Combine(_root.FullName, relative));
        public void Dispose() => _root.Delete(recursive: true);
    }
}

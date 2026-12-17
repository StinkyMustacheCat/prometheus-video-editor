using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Text.RegularExpressions;
using Prometheus.Core.Model;
using Prometheus.Core.Storage;

namespace Prometheus.Client.Services;

internal enum StorageCategory
{
    Project, Media, LinkedMedia, Resources, OtherAssets, Recovery, Export,
    CurrentPrerender, SharedPrerender, AlphaProxy, Waveform, Thumbnail, Temporary
}

internal sealed record StorageRoots(string Prerender, string Proxies, string Waveforms, string LegacyWaveforms,
    string Thumbnails, string Recovery)
{
    internal static string ThumbnailFolder => Environment.GetEnvironmentVariable("PROMETHEUS_THUMBNAIL_CACHE_ROOT") ??
        Path.Combine(Path.GetTempPath(), "Prometheus", "Thumbnails");
    internal static StorageRoots Current => new(PrerenderCache.Root, AlphaPreviewProxy.Cache, WaveformPeakCache.Folder,
        WaveformPeakCache.LegacyFolder, ThumbnailFolder, ProjectStorage.RecoveryDirectory);
}

internal sealed record StorageEntry(string Path, string Root, StorageCategory Category, long Bytes, DateTime Written,
    DateTime Created, bool Removable = false, string? Group = null, string? Source = null);

internal sealed record StorageInventory(IReadOnlyList<StorageEntry> Entries, IReadOnlyDictionary<string, long> FreeSpace,
    int Skipped, bool HasPrerenderClassification)
{
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private const FileAttributes Unsafe = FileAttributes.ReparsePoint | FileAttributes.Directory;
    private static readonly Regex PrerenderTemp = new(
        @"^(?:work-[a-f0-9]{32}\.(?:mp4|mov)(?:\.json)?|export-[a-f0-9]{32}(?:\.ffconcat|-\d+\.(?:mp4|mov)))$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex DerivativeTemp = new(
        @"^[a-f0-9]{64}\.(?:pwf\.[a-f0-9]{32}\.tmp|mov\.[a-f0-9]{32}\.part)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex WebTemp = new(@"^[a-f0-9]{32}\.[a-z0-9]{1,5}\.partial$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal sealed record CleanResult(int Deleted, int Skipped, long RemovedBytes, IReadOnlyDictionary<string, long> FreeDelta,
        bool RemovedCurrentPrerender);

    internal static StorageInventory Scan(Project project, string? path, PrerenderSettings settings,
        IReadOnlyList<string> exports, IReadOnlyList<string> queueFiles, IReadOnlyList<string> recoveries,
        StorageRoots roots, CancellationToken token)
    {
        var entries = new Dictionary<string, StorageEntry>(Paths);
        var linked = new HashSet<string>(Paths);
        var sourceByProxy = new Dictionary<string, string>(Paths);
        var scannedDirectories = new HashSet<string>(Paths);
        var volumes = new HashSet<string>(Paths);
        var skipped = 0;
        var classifiable = true;
        var now = DateTime.UtcNow;
        var assetFolder = path == null ? null : ProjectStorage.GetDataDirectory(path);
        var webFolder = path == null ? null : ProjectStorage.GetWebDirectory(path);
        var projectPath = path == null ? null : Path.GetFullPath(path);
        ProjectRecoveryStore.ResolveRelativeMedia(project, path);
        foreach (var asset in project.Assets)
        {
            token.ThrowIfCancellationRequested();
            if (asset.Source.Kind is "local" or "mgt") Reference(asset.Source.Uri);
            foreach (var rep in asset.Representations) Reference(rep.Locator.Path);
            if (AlphaPreviewProxy.Original(asset) is { } original && AlphaPreviewProxy.Find(original) is { } proxy)
                sourceByProxy.TryAdd(Path.GetFullPath(proxy), original);
        }
        foreach (var resource in project.EffectResources)
        {
            if (resource.Relative && assetFolder != null && !string.IsNullOrEmpty(resource.Uri))
                Reference(Path.Combine(assetFolder, resource.Uri));
            else Reference(resource.Uri);
        }

        if (projectPath != null && ProjectStorage.IsProjectFile(projectPath))
        {
            Add(new FileInfo(projectPath), Path.GetDirectoryName(projectPath)!, StorageCategory.Project);
            Add(new FileInfo(projectPath + ".bak"), Path.GetDirectoryName(projectPath)!, StorageCategory.Recovery);
        }
        if (assetFolder != null && ProjectStorage.IsProjectFile(path!))
        {
            Tree(assetFolder, file =>
            {
                var relative = Path.GetRelativePath(assetFolder, file.FullName);
                if (Inside(file.FullName, webFolder!) && WebTemp.IsMatch(file.Name) && OldTemporary(file, now))
                {
                    Add(file, webFolder!, StorageCategory.Temporary, removable: !linked.Contains(file.FullName));
                    return;
                }
                var top = relative.Split(Path.DirectorySeparatorChar)[0];
                Add(file, assetFolder, top switch
                {
                    "medios" => StorageCategory.Media, "recursos" => StorageCategory.Resources, _ => StorageCategory.OtherAssets
                });
            });
        }
        foreach (var media in linked)
            if (!entries.ContainsKey(media))
                Add(new FileInfo(media), Path.GetDirectoryName(media)!, StorageCategory.LinkedMedia);
        foreach (var recovery in recoveries.Concat(queueFiles).Distinct(Paths))
        {
            token.ThrowIfCancellationRequested();
            if (!Path.IsPathFullyQualified(recovery)) continue;
            Add(new FileInfo(recovery), Path.GetDirectoryName(recovery)!, StorageCategory.Recovery);
            var pth = recovery.EndsWith(".pthproj.bak", StringComparison.OrdinalIgnoreCase) ? recovery[..^4] : recovery;
            if (ProjectStorage.IsProjectFile(pth))
                Tree(ProjectStorage.GetDataDirectory(pth), file => Add(file, Path.GetDirectoryName(pth)!, StorageCategory.Recovery));
        }
        foreach (var export in exports.Distinct(Paths))
        {
            token.ThrowIfCancellationRequested();
            if (!Path.IsPathFullyQualified(export)) continue;
            Add(new FileInfo(export), Path.GetDirectoryName(export)!, StorageCategory.Export);
            var checkpoint = RecoverableExport.Folder(export);
            Tree(checkpoint, file => Add(file, checkpoint, StorageCategory.Recovery));
        }

        var ready = new HashSet<string>(Paths);
        if (Directory.Exists(roots.Prerender) && SafePath(roots.Prerender))
        {
            var active = project.ActiveSequenceId;
            try
            {
                // Use the same keys as playback and export, including their current settings and source identities.
                foreach (var sequence in project.Sequences.Where(sequence => sequence.DurationSeconds > 0))
                {
                    token.ThrowIfCancellationRequested();
                    project.ActiveSequenceId = sequence.Id;
                    foreach (var bar in PrerenderController.InspectBars(project, path, settings, token))
                        ready.Add(bar.Span.Key);
                }
            }
            catch (Exception error) when (ScanError(error) || error is InvalidOperationException or ArgumentException or System.Text.Json.JsonException)
            {
                skipped++;
                classifiable = false;
            }
            finally { project.ActiveSequenceId = active; }
        }

        Top(roots.Prerender, file =>
        {
            if (file.Name.Equals("storage.lock", StringComparison.OrdinalIgnoreCase)) return;
            if (PrerenderTemp.IsMatch(file.Name))
            {
                Add(file, roots.Prerender, StorageCategory.Temporary, OldTemporary(file, now), group: file.FullName);
                return;
            }
            var key = Path.GetFileNameWithoutExtension(file.Name);
            var extension = file.Extension.ToLowerInvariant();
            var recognized = HexKey(key) && extension is ".mp4" or ".mov" or ".json";
            var current = recognized && ready.Contains(key);
            // Other hashed segments may still belong to another project. They are an explicit opt-in.
            Add(file, roots.Prerender, current ? StorageCategory.CurrentPrerender : StorageCategory.SharedPrerender,
                recognized && classifiable, group: recognized ? Path.Combine(roots.Prerender, key) : null);
        });
        Top(roots.Proxies, file =>
        {
            if (DerivativeTemp.IsMatch(file.Name))
                Add(file, roots.Proxies, StorageCategory.Temporary, OldTemporary(file, now));
            else
            {
                sourceByProxy.TryGetValue(file.FullName, out var original);
                Add(file, roots.Proxies, StorageCategory.AlphaProxy, original != null, source: original);
            }
        });
        foreach (var waveforms in new[] { roots.Waveforms, roots.LegacyWaveforms }.Select(Path.GetFullPath).Distinct(Paths))
            Top(waveforms, file =>
            {
                if (DerivativeTemp.IsMatch(file.Name))
                    Add(file, waveforms, StorageCategory.Temporary, OldTemporary(file, now));
                else Add(file, waveforms, StorageCategory.Waveform, file.Extension.Equals(".pwf", StringComparison.OrdinalIgnoreCase) &&
                    HexKey(Path.GetFileNameWithoutExtension(file.Name)));
            });
        Top(roots.Thumbnails, file => Add(file, roots.Thumbnails, StorageCategory.Thumbnail,
            file.Extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase) && HexKey(Path.GetFileNameWithoutExtension(file.Name))));
        foreach (var entry in entries.Values) AddVolume(entry.Path);
        foreach (var root in new[] { projectPath, roots.Prerender, roots.Proxies, roots.Waveforms, roots.Thumbnails, roots.Recovery })
            if (root != null) AddVolume(root);
        return new(entries.Values.ToArray(), Available(volumes), skipped, classifiable);

        void Reference(string? location)
        {
            if (string.IsNullOrEmpty(location) || !Path.IsPathFullyQualified(location)) return;
            try { linked.Add(Path.GetFullPath(location)); }
            catch (Exception error) when (error is ArgumentException or NotSupportedException) { skipped++; }
        }

        void AddVolume(string location)
        {
            var volume = Path.GetPathRoot(Path.GetFullPath(location));
            if (volume != null) volumes.Add(volume);
        }

        void Add(FileInfo file, string root, StorageCategory category, bool removable = false, string? group = null, string? source = null)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (entries.ContainsKey(file.FullName) || !file.Exists || (file.Attributes & Unsafe) != 0) return;
                entries.Add(file.FullName, new(file.FullName, Path.GetFullPath(root), category, file.Length,
                    file.LastWriteTimeUtc, file.CreationTimeUtc, removable && !linked.Contains(file.FullName), group, source));
            }
            catch (Exception error) when (ScanError(error)) { skipped++; }
        }

        void Top(string directory, Action<FileInfo> visit)
        {
            try
            {
                if (!Directory.Exists(directory)) return;
                if (!SafePath(directory)) { skipped++; return; }
                foreach (var file in new DirectoryInfo(directory).EnumerateFiles()) visit(file);
            }
            catch (Exception error) when (ScanError(error)) { skipped++; }
        }

        void Tree(string directory, Action<FileInfo> visit)
        {
            if (!Directory.Exists(directory)) return;
            try
            {
                if (!SafePath(directory)) { skipped++; return; }
                var pending = new Stack<DirectoryInfo>();
                pending.Push(new(directory));
                while (pending.TryPop(out var folder))
                {
                    token.ThrowIfCancellationRequested();
                    if (!scannedDirectories.Add(folder.FullName)) continue;
                    try
                    {
                        foreach (var file in folder.EnumerateFiles()) visit(file);
                        foreach (var child in folder.EnumerateDirectories())
                            if (!child.Attributes.HasFlag(FileAttributes.ReparsePoint)) pending.Push(child);
                            else skipped++;
                    }
                    catch (Exception error) when (ScanError(error)) { skipped++; }
                }
            }
            catch (Exception error) when (ScanError(error)) { skipped++; }
        }
    }

    internal CleanResult Clean(IReadOnlySet<StorageCategory> selection, string prerenderRoot, CancellationToken token)
    {
        var planned = Entries.Where(entry => entry.Removable && selection.Contains(entry.Category)).ToArray();
        var volumes = planned.Select(entry => Path.GetPathRoot(entry.Path)!).Distinct(Paths).ToArray();
        var protectedGroups = Entries.Where(entry => !entry.Removable && entry.Group != null)
            .Select(entry => entry.Group!).ToHashSet(Paths);
        var before = Available(volumes);
        var root = Path.GetFullPath(prerenderRoot);
        using var lease = planned.Any(entry => Paths.Equals(entry.Root, root)) && SafePath(root)
            ? PrerenderCache.TryLease(root, exclusive: true) : null;
        var removedCurrent = false;
        var deleted = 0;
        var skipped = 0;
        long removedBytes = 0;
        foreach (var group in planned.GroupBy(entry => entry.Group ?? entry.Path, Paths))
        {
            token.ThrowIfCancellationRequested();
            var files = group.ToArray();
            if (Paths.Equals(files[0].Root, root) && lease == null) { skipped += files.Length; continue; }
            // If a companion was protected, leave the whole cache entry intact.
            if (files[0].Group is { } key && protectedGroups.Contains(key))
            { skipped += files.Length; continue; }
            var handles = new List<FileStream>();
            try
            {
                foreach (var file in files)
                {
                    if (!Inside(file.Path, file.Root) || !SafePath(file.Path) || (File.GetAttributes(file.Path) & Unsafe) != 0 ||
                        file.Source != null && !File.Exists(file.Source))
                        throw new IOException("El archivo ya no se puede limpiar.");
                    var handle = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Delete);
                    handles.Add(handle);
                    if (handle.Length != file.Bytes || File.GetLastWriteTimeUtc(file.Path) != file.Written ||
                        File.GetCreationTimeUtc(file.Path) != file.Created)
                        throw new IOException("El archivo cambió desde el análisis.");
                }
                foreach (var file in files.OrderBy(file => Path.GetExtension(file.Path).Equals(".json", StringComparison.OrdinalIgnoreCase)))
                {
                    try
                    {
                        File.Delete(file.Path);
                        deleted++;
                        removedBytes += file.Bytes;
                        removedCurrent |= file.Category == StorageCategory.CurrentPrerender;
                    }
                    catch (Exception error) when (ScanError(error)) { skipped++; }
                }
            }
            catch (Exception error) when (ScanError(error)) { skipped += files.Length; }
            finally { foreach (var handle in handles) handle.Dispose(); }
        }
        var after = Available(volumes);
        return new(deleted, skipped, removedBytes, after.Where(volume => before.ContainsKey(volume.Key))
            .ToDictionary(volume => volume.Key, volume => volume.Value - before[volume.Key], Paths), removedCurrent);
    }

    private static bool SafePath(string path)
    {
        try
        {
            for (var current = Path.GetFullPath(path); current != null; current = Path.GetDirectoryName(current))
                if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint)) return false;
            return true;
        }
        catch (Exception error) when (ScanError(error)) { return false; }
    }

    private static bool Inside(string path, string root) => path.StartsWith(
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    private static bool HexKey(string name) => name.Length == 64 && name.All(Uri.IsHexDigit);
    private static bool OldTemporary(FileInfo file, DateTime now) => file.LastWriteTimeUtc < now.AddDays(-2) &&
        file.CreationTimeUtc < now.AddDays(-2);
    private static bool ScanError(Exception error) => error is IOException or UnauthorizedAccessException;

    private static Dictionary<string, long> Available(IEnumerable<string> volumes)
    {
        var result = new Dictionary<string, long>(Paths);
        foreach (var root in volumes)
            try
            {
                var drive = new DriveInfo(root);
                if (drive.IsReady) result[root] = drive.AvailableFreeSpace;
            }
            catch (Exception error) when (ScanError(error) || error is ArgumentException) { }
        return result;
    }
}

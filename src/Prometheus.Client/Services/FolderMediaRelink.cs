using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Prometheus.Core.Model;
using Prometheus.Core.Storage;

namespace Prometheus.Client.Services;

internal static class FolderMediaRelink
{
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;

    internal sealed record Item(Asset Asset, string? OldPath, Match? File = null, string? Problem = null,
        IReadOnlyList<string>? Candidates = null);
    internal sealed record Match(string Path, Asset Probed, long Bytes, long LastWriteTicks, int Confidence);
    internal sealed record Roots(string? Old, string New);
    private readonly record struct Choice(string? Path, int Confidence, string? Problem = null, string[]? Candidates = null);

    internal static Item[] Missing(Project project, string? projectPath) =>
        project.Assets.Select(asset => new Item(asset, ProjectMediaRecovery.RecordedPath(asset, projectPath)))
            .Where(item => item.OldPath != null && !File.Exists(item.OldPath)).ToArray();

    internal static Roots FromAnchor(string oldFile, string newFile)
    {
        var oldFolder = Path.GetDirectoryName(oldFile)!;
        var newFolder = Path.GetDirectoryName(newFile)!;
        while (CommonTail(oldFolder, newFolder) && Path.GetDirectoryName(oldFolder) is { } oldParent &&
            Path.GetDirectoryName(newFolder) is { } newParent && !IsVolumeRoot(oldParent) && !IsVolumeRoot(newParent))
            (oldFolder, newFolder) = (oldParent, newParent);
        return new(oldFolder, newFolder);
    }

    internal static Roots ForFolder(IReadOnlyList<Item> items, string folder)
    {
        var prior = items.Select(item => item.OldPath).OfType<string>().ToArray();
        var common = prior.Length == 0 ? null : Path.GetDirectoryName(prior[0]);
        while (common != null && !IsVolumeRoot(common) && !prior.All(path => RelativeInside(common, path) != null))
            common = Path.GetDirectoryName(common);
        return new(common == null || IsVolumeRoot(common) ? null : common, Path.GetFullPath(folder));
    }

    internal static async Task<Item> PickAsync(Project project, Item item, string path, CancellationToken token = default)
    {
        var full = Path.GetFullPath(path);
        var before = new FileInfo(full);
        var bytes = before.Length;
        var ticks = before.LastWriteTimeUtc.Ticks;
        var candidate = await MediaRelinkService.CheckAsync(project, item.Asset, full, token);
        var result = new Match(full, candidate, bytes, ticks, 3);
        CheckUnchanged(result);
        return item with { File = result, Problem = null, Candidates = null };
    }

    internal static async Task<Item[]> SearchAsync(Project project, IReadOnlyList<Item> items, Roots roots,
        CancellationToken token = default)
    {
        if (IsVolumeRoot(roots.New))
            throw new InvalidOperationException("Selecciona la carpeta que contiene los medios.");
        var choices = await Task.Run(() =>
        {
            var files = ProjectMediaRecovery.EnumerateFiles(roots.New, token).ToLookup(path => Path.GetFileName(path), Paths);
            return items.Select(item =>
            {
                token.ThrowIfCancellationRequested();
                return item.File == null ? Find(item, roots, files) : default;
            }).ToArray();
        }, token);
        var results = new List<Item>(items.Count);
        for (var i = 0; i < items.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var item = items[i];
            var choice = choices[i];
            if (item.File != null || choice.Path == null)
            {
                results.Add(item.File != null ? item : item with { Problem = choice.Problem, Candidates = choice.Candidates });
                continue;
            }
            try
            {
                var ready = await PickAsync(project, item, choice.Path, token);
                if (!MatchesFormat(project, item.Asset, ready.File!.Probed))
                    results.Add(item with { Problem = "Los datos del medio difieren. Revisa el archivo." });
                else
                    results.Add(ready with { File = ready.File with { Confidence = choice.Confidence } });
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or
                InvalidOperationException or TimeoutException or System.Text.Json.JsonException or NotSupportedException)
            {
                results.Add(item with { Problem = "Revisa el archivo: " + error.Message });
            }
        }

        // Distinct sources with identical names must not accidentally claim the same physical file.
        foreach (var group in results.Select((item, index) => (item, index)).Where(entry => entry.item.File != null)
            .GroupBy(entry => entry.item.File!.Path, Paths))
        {
            var entries = group.ToArray();
            var highest = entries.Max(entry => entry.item.File!.Confidence);
            var preferred = entries.Where(entry => entry.item.File!.Confidence == highest)
                .Select(entry => entry.item.OldPath).Distinct(Paths).ToArray();
            foreach (var (item, index) in entries)
                if (preferred.Length > 1 || !Paths.Equals(preferred[0], item.OldPath))
                    results[index] = item with { File = null, Problem = "Este archivo también coincide con otro medio.",
                        Candidates = [item.File!.Path] };
        }
        return results.ToArray();
    }

    internal static int Apply(Project project, string? projectPath, IReadOnlyList<Item> items)
    {
        var ready = items.Where(item => item.File != null).ToArray();
        foreach (var item in ready)
        {
            var current = project.Assets.SingleOrDefault(asset => asset.Id == item.Asset.Id);
            if (current == null || !Paths.Equals(item.OldPath, ProjectMediaRecovery.RecordedPath(current, projectPath)))
                throw new InvalidOperationException("Cambió la referencia de un medio. Revisa las coincidencias otra vez.");
            CheckUnchanged(item.File!);
            ProjectMediaRecovery.ValidateReplacement(project, current, item.File!.Probed);
        }
        foreach (var item in ready)
            ProjectMediaRecovery.Relink(project, project.Assets.Single(asset => asset.Id == item.Asset.Id),
                item.File!.Path, item.File.Probed);
        return ready.Length;
    }

    private static void CheckUnchanged(Match match)
    {
        var file = new FileInfo(match.Path);
        if (!file.Exists || file.Length != match.Bytes || file.LastWriteTimeUtc.Ticks != match.LastWriteTicks)
            throw new IOException("El archivo cambió después de la revisión: " + match.Path);
    }

    private static Choice Find(Item item, Roots roots,
        ILookup<string, string> files)
    {
        if (item.OldPath == null) return default;
        var rep = item.Asset.Representations.FirstOrDefault(entry => ReferenceEquals(entry.Locator, item.Asset.EffectiveLocator));
        var matchingNames = files[Path.GetFileName(item.OldPath)];
        var possible = matchingNames.Where(path => SameStoredFile(rep, path)).ToArray();
        if (possible.Length == 0)
            return new(null, 0, matchingNames.Any() ? "El nombre coincide pero los datos del archivo difieren." : null);

        if (roots.Old != null && RelativeInside(roots.Old, item.OldPath) is { } relative)
        {
            var expected = Path.GetFullPath(relative, roots.New);
            if (possible.FirstOrDefault(path => Paths.Equals(path, expected)) is { } mapped)
                return new(mapped, 2);
        }
        if (possible.Length == 1) return new(possible[0], 1);
        var ranked = possible.Select(path => (path, depth: CommonFolders(item.OldPath, path)))
            .OrderByDescending(candidate => candidate.depth).ToArray();
        if (ranked[0].depth > ranked[1].depth) return new(ranked[0].path, 2);
        return new(null, 0, $"Hay {possible.Length} coincidencias. Elige el archivo correcto.", possible.Order(Paths).ToArray());
    }

    private static bool SameStoredFile(MediaRepresentation? rep, string path)
    {
        try
        {
            if (rep?.SizeBytes > 0 && new FileInfo(path).Length != rep.SizeBytes) return false;
            if (rep?.Sha256 is not { Length: > 0 } hash) return true;
            using var input = File.OpenRead(path);
            return Paths.Equals(hash, Convert.ToHexString(SHA256.HashData(input)));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool MatchesFormat(Project project, Asset original, Asset candidate)
    {
        var streams = ProjectMediaRecovery.ValidateReplacement(project, original, candidate);
        return original.Streams.Where(stream => streams.ContainsKey(stream.Id)).All(stream =>
        {
            var other = streams[stream.Id];
            return (stream.Kind != "video" || stream.NominalFps == other.NominalFps) &&
                (stream.Width is not > 0 || stream.Width == other.Width) &&
                (stream.Height is not > 0 || stream.Height == other.Height) &&
                (stream.Channels is not > 0 || stream.Channels == other.Channels) &&
                (stream.Kind == "image" || stream.Duration.Seconds <= 0 ||
                    Math.Abs(stream.Duration.Seconds - other.Duration.Seconds) <= .05);
        });
    }

    private static string? RelativeInside(string folder, string file)
    {
        var relative = Path.GetRelativePath(folder, file);
        return Path.IsPathRooted(relative) || relative == ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ? null : relative;
    }

    private static int CommonFolders(string oldFile, string newFile)
    {
        var depth = 0;
        var left = Path.GetDirectoryName(oldFile);
        var right = Path.GetDirectoryName(newFile);
        while (left != null && right != null && CommonTail(left, right))
        {
            depth++;
            left = Path.GetDirectoryName(left);
            right = Path.GetDirectoryName(right);
        }
        return depth;
    }

    private static bool CommonTail(string left, string right) =>
        !IsVolumeRoot(left) && !IsVolumeRoot(right) && Paths.Equals(Path.GetFileName(left), Path.GetFileName(right));

    private static bool IsVolumeRoot(string path) => Paths.Equals(Path.GetPathRoot(path), path);
}


using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Prometheus.Core.Model;
using Prometheus.Core.Storage;

namespace Prometheus.Client.Services;

// The receipt lives beside the download, so releasing it changes storage rather
// than the editing history. Its locator stays valid across save, undo and reopen.
internal static class ManagedWebDownload
{
    internal static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    internal const string Suffix = ".download.json";
    internal sealed class SourceChangedException() : IOException(
        "El origen entrega un archivo distinto al liberado. Puedes reconectar manualmente una fuente.");

    internal sealed record Receipt(string ProjectPath, string ProjectId, string AssetId, string Url,
        string Role, long Length, long Written, long Created, string? ReleasedHash = null,
        bool Shared = false, string[]? Checkpoints = null);

    internal static string ReceiptPath(string media) => media + Suffix;

    internal static bool Register(string file, string projectPath, string projectId, Asset asset, string role)
    {
        if (!InWebFolder(file, projectPath) || !Safe(file)) return false;
        using var gate = Lock(file);
        if (File.Exists(ReceiptPath(file))) return false;
        var stamp = new FileInfo(file);
        Write(file, new(Path.GetFullPath(projectPath), projectId, asset.Id, asset.Source.Uri, role,
            stamp.Length, stamp.LastWriteTimeUtc.Ticks, stamp.CreationTimeUtc.Ticks));
        return true;
    }

    internal static Receipt? For(string projectId, Asset asset, MediaRepresentation representation, string? owner = null)
    {
        var file = representation.Locator.Path;
        if (asset.Source.Kind != "web" || !Path.IsPathFullyQualified(file) ||
            Read(file) is not { } receipt || receipt.ProjectId != projectId || receipt.AssetId != asset.Id ||
            receipt.Url != asset.Source.Uri || receipt.Role != representation.Role ||
            !InWebFolder(file, receipt.ProjectPath) ||
            owner != null && !Paths.Equals(Path.GetFullPath(owner), receipt.ProjectPath)) return null;
        return receipt;
    }

    internal static bool IsReleased(string projectId, Asset asset, string? path) =>
        path != null && !File.Exists(path) && asset.Representations.Any(rep =>
            Paths.Equals(path, rep.Locator.Path) && For(projectId, asset, rep)?.ReleasedHash != null);



    internal static Receipt? Read(string file)
    {
        try
        {
            var info = new FileInfo(ReceiptPath(file));
            if (!info.Exists || info.Length is <= 0 or > 65536 || !Safe(info.FullName)) return null;
            var receipt = JsonSerializer.Deserialize<Receipt>(File.ReadAllBytes(info.FullName));
            return receipt != null && !string.IsNullOrWhiteSpace(receipt.ProjectPath) &&
                Path.IsPathFullyQualified(receipt.ProjectPath) && receipt.Length > 0 ? receipt : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or JsonException)
        { return null; }
    }

    internal static IEnumerable<string> References(Project project)
    {
        foreach (var asset in project.Assets)
        {
            if (asset.Source.Kind is "local" or "mgt" && Path.IsPathFullyQualified(asset.Source.Uri))
                yield return Path.GetFullPath(asset.Source.Uri);
            foreach (var rep in asset.Representations)
                if (Path.IsPathFullyQualified(rep.Locator.Path))
                    yield return Path.GetFullPath(rep.Locator.Path);
        }
    }

    internal static void ProtectExternalReferences(Project project, string projectPath)
    {
        foreach (var file in References(project).Distinct(Paths))
        {
            if (InWebFolder(file, projectPath) || !File.Exists(ReceiptPath(file))) continue;
            using var gate = Lock(file);
            if (Read(file) is { Shared: false } receipt && !Paths.Equals(receipt.ProjectPath, projectPath))
                Write(file, receipt with { Shared = true });
        }
    }

    internal static void ProtectCheckpoint(Project project, string manifest)
    {
        foreach (var file in References(project).Distinct(Paths))
        {
            if (!File.Exists(ReceiptPath(file))) continue;
            using var gate = Lock(file);
            if (Read(file) is not { } receipt) continue;
            var remaining = (receipt.Checkpoints ?? []).Where(File.Exists).ToHashSet(Paths);
            remaining.Add(manifest);
            Write(file, receipt with { Checkpoints = remaining.ToArray() });
        }
    }

    internal static bool Protected(Receipt receipt) => receipt.Shared ||
        (receipt.Checkpoints ?? []).Any(File.Exists);

    internal static bool MatchesFile(string path, Receipt receipt)
    {
        if (!Safe(path)) return false;
        var file = new FileInfo(path);
        return file.Exists && file.Length == receipt.Length &&
            file.LastWriteTimeUtc.Ticks == receipt.Written && file.CreationTimeUtc.Ticks == receipt.Created;
    }

    internal static async Task VerifyLegacyAsync(Stream remote, long? remoteLength, string path, string projectPath,
        string projectId, Asset asset, string role, CancellationToken cancellation)
    {
        if (!InWebFolder(path, projectPath) || !Safe(path))
            throw new IOException("La descarga está fuera de su carpeta administrada.");
        using var gate = Lock(path);
        if (File.Exists(ReceiptPath(path))) throw new IOException("El archivo ya tiene un comprobante de descarga.");
        using var local = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            131072, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var stamp = new FileInfo(path);
        if (remoteLength.HasValue && local.Length != remoteLength.Value) throw new SourceChangedException();
        var existingHash = await SHA256.HashDataAsync(local, cancellation);
        var candidateHash = await SHA256.HashDataAsync(remote, cancellation);
        if (!CryptographicOperations.FixedTimeEquals(existingHash, candidateHash)) throw new SourceChangedException();
        cancellation.ThrowIfCancellationRequested();
        Write(path, new(projectPath, projectId, asset.Id, asset.Source.Uri, role,
            local.Length, stamp.LastWriteTimeUtc.Ticks, stamp.CreationTimeUtc.Ticks));
    }

    internal static async Task ReleaseAsync(string path, Receipt expected, CancellationToken cancellation)
    {
        using var gate = Lock(path);
        var current = Read(path);
        if (current == null || !SameDownload(expected, current) || Protected(current) || !MatchesFile(path, current))
            throw new IOException("La descarga cambió o ya no es de uso exclusivo.");
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Delete,
            131072, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (file.Length != current.Length || !MatchesFile(path, current))
            throw new IOException("El archivo cambió después de la revisión.");
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(file, cancellation));
        cancellation.ThrowIfCancellationRequested();
        // Persist and flush the fingerprint before deleting any bytes. After
        // interruption an existing file is still connected and can be reviewed.
        if (!MatchesFile(path, current)) throw new IOException("El archivo cambió durante la comprobación.");
        Write(path, current with { ReleasedHash = hash });
        File.Delete(path);
    }

    internal static async Task RestoreAsync(string staged, string path, Receipt expected, CancellationToken cancellation)
    {
        using var gate = Lock(path);
        var current = Read(path);
        if (current == null || !SameDownload(expected, current) || current.ReleasedHash is not { } hash ||
            !InWebFolder(path, current.ProjectPath) || !Safe(Path.GetDirectoryName(path)!) || File.Exists(path))
            throw new IOException("La referencia liberada cambió mientras se descargaba.");
        using (var input = new FileStream(staged, FileMode.Open, FileAccess.Read, FileShare.Read,
                   131072, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            if (input.Length != current.Length ||
                !string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(input, cancellation)), hash, StringComparison.Ordinal))
                throw new SourceChangedException();
        }

        cancellation.ThrowIfCancellationRequested();
        // Preserve both timestamps from the verified original. Windows can
        // also retain the original creation time when a deleted name is reused.
        File.SetCreationTimeUtc(staged, new DateTime(current.Created, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(staged, new DateTime(current.Written, DateTimeKind.Utc));
        File.Move(staged, path);
    }

    internal static bool SameDownload(Receipt left, Receipt right) =>
        left.ProjectId == right.ProjectId && Paths.Equals(left.ProjectPath, right.ProjectPath) &&
        left.AssetId == right.AssetId && left.Url == right.Url && left.Role == right.Role &&
        left.Length == right.Length && left.Written == right.Written && left.Created == right.Created &&
        left.ReleasedHash == right.ReleasedHash;

    internal static bool InWebFolder(string file, string projectPath) =>
        Path.IsPathFullyQualified(file) &&
        Paths.Equals(Path.GetDirectoryName(Path.GetFullPath(file)), ProjectStorage.GetWebDirectory(projectPath));

    private static FileStream Lock(string file)
    {
        var lockFile = ReceiptPath(file) + ".lock";
        if (!Safe(Path.GetDirectoryName(file)!) || File.Exists(lockFile) && !Safe(lockFile))
            throw new IOException("La descarga está en una ruta redirigida o inaccesible.");
        return new FileStream(lockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private static void Write(string file, Receipt receipt)
    {
        var destination = ReceiptPath(file);
        if (File.Exists(destination) && !Safe(destination)) throw new IOException("El comprobante está redirigido.");
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, receipt);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, destination, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static bool Safe(string path)
    {
        try
        {
            for (var current = Path.GetFullPath(path); current != null; current = Path.GetDirectoryName(current))
                if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint)) return false;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }
}

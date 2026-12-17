using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Prometheus.Core.Model;
using Prometheus.Core.Storage;

namespace Prometheus.Client.Services;

internal sealed record ExportQueueJob(string Id, string OutputPath, string ProjectId, string ProjectName,
    string SequenceId, string SequenceName, string? ProjectPath, int Revision, GpuExportOptions Options,
    ExportInspection Inspection, int? Width, int? Height, DateTime CreatedUtc,
    string State = "prepared", string? Error = null, DateTime? FinishedUtc = null,
    ExportEncoder? Encoder = null, int ReusedVideoFrames = 0, ExportFollowUp? FollowUp = null,
    ExportFollowUpResult? FollowUpResult = null);

internal sealed record ExportQueueFailure(string EventId, string JobId, int Revision, DateTime FailedUtc, string Error,
    string? OutputPath = null);

internal sealed record ExportQueueIndex(List<ExportQueueJob> Jobs, List<ExportQueueFailure> Failures)
{
    public ExportQueueIndex() : this([], []) { }
}

/// <summary>One editor owns a queue directory. The index commits jobs and failure notices together.</summary>
internal sealed class ExportQueueStore : IDisposable
{
    private readonly string _root;
    private readonly FileStream _lock;
    private string IndexPath => Path.Combine(_root, "queue.json");

    internal ExportQueueStore(string root)
    {
        _root = Path.GetFullPath(root);
        Directory.CreateDirectory(_root);
        _lock = new FileStream(Path.Combine(_root, "queue.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    internal ExportQueueIndex Load()
    {
        if (!File.Exists(IndexPath)) return new();
        var index = JsonSerializer.Deserialize<ExportQueueIndex>(File.ReadAllText(IndexPath));
        if (index?.Jobs == null || index.Failures == null)
            throw new InvalidDataException("El archivo de la cola no es válido.");
        return index;
    }

    internal void Save(ExportQueueIndex index)
    {
        var temporary = IndexPath + ".tmp";
        using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(file, index);
            file.Flush(flushToDisk: true);
        }
        File.Move(temporary, IndexPath, overwrite: true);
    }

    internal string SnapshotPath(string id) =>
        Path.Combine(_root, Guid.ParseExact(id, "N").ToString("N") + ".pthproj");

    internal void SaveSnapshot(string id, Project project, string? resourcePath)
    {
        var path = SnapshotPath(id);
        ProjectRecoveryStore.ResolveRelativeMedia(project, resourcePath);
        ProjectController.CopyLutResources(project, resourcePath, path);
        MgtImageStore.CopyReferenced(project, resourcePath, path);
        SamMaskTrackStore.CopyReferenced(project, resourcePath, path);
        ProjectStore.SaveTransactional(project, path);
        if (ManagedWebDownload.References(project).Any(file => File.Exists(ManagedWebDownload.ReceiptPath(file))))
        {
            File.WriteAllText(DownloadPin(path), "");
            ManagedWebDownload.ProtectCheckpoint(project, DownloadPin(path));
        }
    }

    internal void RemoveSnapshot(string id)
    {
        var path = SnapshotPath(id);
        File.Delete(path);
        File.Delete(path + ".bak");
        File.Delete(DownloadPin(path));
        var resources = Path.GetFullPath(ProjectStorage.GetDataDirectory(path));
        if (string.Equals(Path.GetDirectoryName(resources), _root, StringComparison.OrdinalIgnoreCase) &&
            Directory.Exists(resources) && !File.GetAttributes(resources).HasFlag(FileAttributes.ReparsePoint))
            Directory.Delete(resources, recursive: true);
    }

    internal void ReleaseDownloadPins(string id) => File.Delete(DownloadPin(SnapshotPath(id)));

    private static string DownloadPin(string snapshot) => snapshot + ".download-use";

    public void Dispose() => _lock.Dispose();
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Prometheus.Core.Model;
using Prometheus.Core.Storage;

namespace Prometheus.Client.Services;

/// <summary>Serializes GUI and MCP jobs on the UI thread. Only the rendering and snapshot I/O run off-thread.</summary>
internal sealed class ExportQueueService : IDisposable
{
    private readonly ProjectController _controller;
    private readonly ExportQueueStore? _store;
    private readonly HashSet<string> _preparing = new(StringComparer.OrdinalIgnoreCase);
    private ExportQueueIndex _index = new();
    private string? _inlineDestination;
    private CancellationTokenSource? _inlineCancellation;
    private readonly List<InlineJob> _inlineJobs = new();
    internal sealed record InlineJob(string JobId, string ProjectId, string? SequenceId, string Kind, string OutputPath,
        string State, double? Progress = null, string? Message = null, object? Result = null,
        string? ProjectPath = null, ExportFollowUp? FollowUp = null, ExportFollowUpResult? FollowUpResult = null,
        GpuExportOptions? Options = null, ExportTimeRange? Range = null);
    internal IReadOnlyList<InlineJob> InlineJobs => _inlineJobs;
    private bool _storageMaintenance;
    private string? _activeId;
    private CancellationTokenSource? _activeCancellation;
    private Task _runTask = Task.CompletedTask;
    private double _progress;
    private bool _armed;
    private bool _suspended;

    internal event Action? Changed;
    internal string? AvailabilityError { get; private set; }
    internal bool HasActiveWork => _activeId != null || _preparing.Count > 0;
    internal bool IsRendering => _inlineDestination != null || _activeId != null || _storageMaintenance;
    internal IReadOnlyList<ExportQueueJob> Jobs => _index.Jobs;
    internal IReadOnlyList<ExportQueueFailure> Failures => _index.Failures;
    internal string[] SnapshotFiles(string projectId) => _store == null ? [] :
        Jobs.Where(job => job.ProjectId == projectId).Select(job => _store.SnapshotPath(job.Id)).ToArray();

    internal string[] DownloadProtectionSnapshots() => _store == null ? [] :
        Jobs.Where(job => job.State != "completed" || job.Options.Recoverable && Directory.Exists(RecoverableExport.Folder(job.OutputPath)))
            .Select(job => _store.SnapshotPath(job.Id)).ToArray();

    internal ExportQueueService(ProjectController controller)
    {
        _controller = controller;
        var root = Environment.GetEnvironmentVariable("PROMETHEUS_EXPORT_QUEUE_ROOT");
        if (string.IsNullOrWhiteSpace(root))
            root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Prometheus", "ExportQueue");
        try
        {
            _store = new ExportQueueStore(root);
            _index = _store.Load();
            if (_index.Jobs.Any(job => job.State is "running" or "cancelling"))
            {
                var jobs = _index.Jobs.Select(job => job.State is "running" or "cancelling"
                    ? job with { State = "interrupted", FinishedUtc = DateTime.UtcNow } : job).ToList();
                Commit(_index with { Jobs = jobs });
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                                      System.Text.Json.JsonException or InvalidDataException or ArgumentException)
        {
            _store?.Dispose();
            AvailabilityError = "No se pudo abrir la cola de exportación. " + error.Message;
        }
    }

    internal ExportQueueJob Find(string id) => Jobs.FirstOrDefault(job => job.Id == id)
        ?? throw new ArgumentException("Exportación no encontrada.");

    internal double Progress(ExportQueueJob job) => job.State == "completed" ? 1 : job.Id == _activeId ? _progress : 0;

    internal async Task<ExportQueueJob> PrepareAsync(Project snapshot, string? resourcePath,
        string? projectPath, string outputPath, GpuExportOptions options, bool start,
        CancellationToken cancellation = default, ExportFollowUp? followUp = null)
    {
        EnsureAvailable();
        if (start && IsRendering) throw new InvalidOperationException("Ya hay una exportación en curso.");
        if (!Path.IsPathFullyQualified(outputPath)) throw new ArgumentException("Indica una ruta de salida absoluta.");
        outputPath = Path.GetFullPath(outputPath);
        EnsureDestinationFree(outputPath);
        _preparing.Add(outputPath);
        var id = Guid.NewGuid().ToString("N");
        var snapshotWritten = false;
        try
        {
            var checkpoint = options.Resume
                ? await Task.Run(() => RecoverableExport.Find(outputPath), cancellation)
                    ?? throw new InvalidOperationException("No hay una exportación guardada para ese destino.")
                : null;
            if (checkpoint != null)
                options = checkpoint.Options with { Recoverable = true, Resume = true, Overwrite = options.Overwrite };
            var inspection = checkpoint == null
                ? await SequenceExportService.InspectAsync(snapshot, resourcePath, outputPath, options, cancellation)
                : new ExportInspection(checkpoint.StartSeconds, checkpoint.EndSeconds, [], []);
            if (!inspection.Ready)
                throw new InvalidOperationException(string.Join(Environment.NewLine, inspection.Issues));
            if (options.Recoverable)
            {
                var space = checkpoint?.Space ?? RecoverableExport.Estimate(outputPath,
                    inspection.EndSeconds - inspection.StartSeconds, options.VideoBitrateMbps, options.AudioBitrateKbps);
                if (!space.Fits) throw new IOException("Espacio insuficiente. " + space.Description);
            }

            var sequence = snapshot.ActiveSequence ?? throw new InvalidOperationException("No hay montaje activo.");
            var job = new ExportQueueJob(id, outputPath, checkpoint?.ProjectId ?? snapshot.Id,
                checkpoint?.ProjectName ?? snapshot.Name, checkpoint?.SequenceId ?? sequence.Id,
                checkpoint == null || checkpoint.SequenceId == sequence.Id ? sequence.Name : "Montaje guardado",
                checkpoint == null || checkpoint.ProjectId == snapshot.Id &&
                    string.Equals(checkpoint.SourceProjectPath, resourcePath, StringComparison.OrdinalIgnoreCase) ? projectPath : null,
                checkpoint?.Revision ?? snapshot.Revision, options, inspection,
                options.Format == ExportFormat.Wav ? null : options.Width ?? sequence.Width,
                options.Format == ExportFormat.Wav ? null : options.Height ?? sequence.Height, DateTime.UtcNow,
                start ? "queued" : "prepared", FollowUp: followUp);

            snapshotWritten = true;
            await Task.Run(() => _store!.SaveSnapshot(id, snapshot, resourcePath), cancellation);
            cancellation.ThrowIfCancellationRequested();
            EnsureAvailable();
            if (start && IsRendering) throw new InvalidOperationException("Ya hay una exportación en curso.");
            Commit(_index with { Jobs = [.. Jobs, job] });
            snapshotWritten = false;
            if (start)
            {
                _armed = true;
                Pump();
            }
            return Find(id);
        }
        finally
        {
            _preparing.Remove(outputPath);
            if (snapshotWritten) RemoveSnapshot(id);
        }
    }

    internal int StartPrepared()
    {
        EnsureAvailable();
        _controller.AnalysisWork.EnsureIdle();
        var jobs = Jobs.Select(job => job.State == "prepared" ? job with { State = "queued" } : job).ToList();
        var count = jobs.Count(job => job.State == "queued");
        Commit(_index with { Jobs = jobs });
        _armed = true;
        Pump();
        return count;
    }

    internal ExportQueueJob Retry(string id)
    {
        EnsureAvailable();
        _controller.AnalysisWork.EnsureIdle();
        var job = Find(id);
        if (job.State is not ("failed" or "interrupted" or "cancelled"))
            throw new InvalidOperationException("El trabajo no se puede reintentar en su estado actual.");
        EnsureDestinationFree(job.OutputPath, id);
        var checkpoint = job.Options.Recoverable ? RecoverableExport.Find(job.OutputPath) : null;
        if (checkpoint != null && (checkpoint.ProjectId != job.ProjectId || checkpoint.SequenceId != job.SequenceId ||
                                  checkpoint.Revision != job.Revision))
            throw new InvalidOperationException("El destino contiene tramos recuperables de otra revisión.");
        Update(job with { State = "queued", Error = null, FinishedUtc = null, FollowUpResult = null,
            Options = job.Options with { Resume = checkpoint != null } });
        _armed = true;
        Pump();
        return Find(id);
    }

    internal ExportQueueJob Cancel(string id)
    {
        EnsureAvailable();
        var job = Find(id);
        if (job.State == "running")
        {
            Update(job with { State = "cancelling" });
            _activeCancellation?.Cancel();
        }
        else if (job.State is "prepared" or "queued")
            Update(job with { State = "cancelled", FinishedUtc = DateTime.UtcNow });
        return Find(id);
    }

    internal void Remove(string id)
    {
        EnsureAvailable();
        var job = Find(id);
        if (job.State is "running" or "cancelling")
            throw new InvalidOperationException("Cancela el trabajo antes de quitarlo.");
        var hasCheckpoint = job.Options.Recoverable && RecoverableExport.Find(job.OutputPath) != null;
        Commit(_index with { Jobs = Jobs.Where(j => j.Id != id).ToList() });
        // A resumable export can still refer to LUTs and masks in the saved revision.
        if (!hasCheckpoint) RemoveSnapshot(id);
    }

    internal void AddPremiereFailure(ExportQueueFailure failure)
    {
        var next = _index with { Failures = [.. Failures, failure] };
        if (AvailabilityError == null)
        {
            try { Commit(next); return; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { ReportStorageError(error); }
        }
        // The live bridge can still report this failure if the index is unavailable.
        _index = next;
    }

    internal bool Acknowledge(string eventId)
    {
        EnsureAvailable();
        var remaining = Failures.Where(failure => failure.EventId != eventId).ToList();
        if (remaining.Count == Failures.Count) return false;
        Commit(_index with { Failures = remaining });
        return true;
    }

    internal void BeginStorageMaintenance()
    {
        if (_suspended || IsRendering || _preparing.Count > 0)
            throw new InvalidOperationException("Espera a que terminen las exportaciones en curso.");
        _storageMaintenance = true;
        Changed?.Invoke();
    }

    internal void EndStorageMaintenance()
    {
        _storageMaintenance = false;
        Pump();
        Changed?.Invoke();
    }

    internal string? BeginInline(string destination, CancellationTokenSource? cancellation = null, string kind = "video",
        ExportFollowUp? followUp = null, string? projectId = null, string? projectPath = null,
        string? sequenceId = null, GpuExportOptions? options = null, ExportTimeRange? range = null)
    {
        if (_suspended) throw new InvalidOperationException("El editor se está cerrando.");
        if (IsRendering) throw new InvalidOperationException("Ya hay una exportación en curso.");
        destination = Path.GetFullPath(destination);
        EnsureDestinationFree(destination);
        _inlineDestination = destination;
        _inlineCancellation = cancellation;
        if (cancellation != null)
        {
            _inlineJobs.Insert(0, new(Guid.NewGuid().ToString("N"), projectId ?? _controller.CurrentProject.Id,
                sequenceId ?? _controller.CurrentProject.ActiveSequenceId, kind, destination, "running",
                ProjectPath: projectId == null ? _controller.CurrentProjectPath : projectPath, FollowUp: followUp,
                Options: options, Range: range));
            if (_inlineJobs.Count > 40) _inlineJobs.RemoveAt(40);
        }
        Changed?.Invoke();
        return cancellation == null ? null : _inlineJobs[0].JobId;
    }

    internal void RecordInlineFollowUp(string id, ExportFollowUpResult result)
    {
        var at = _inlineJobs.FindIndex(job => job.JobId == id);
        if (at >= 0) _inlineJobs[at] = _inlineJobs[at] with { FollowUpResult = result };
    }

    internal InlineJob? FindInline(string id) => _inlineJobs.FirstOrDefault(job => job.JobId == id);

    internal InlineJob CancelInline(string id)
    {
        var job = FindInline(id) ?? throw new ArgumentException("Exportación no encontrada.");
        if (_inlineCancellation != null && _inlineJobs[0].JobId == id && job.State == "running")
        {
            UpdateInline("cancelling", message: "Cancelando…");
            _inlineCancellation.Cancel();
        }
        return FindInline(id)!;
    }

    internal void UpdateInline(string state, double? progress = null, string? message = null, object? result = null)
    {
        if (_inlineCancellation == null) return;
        var current = _inlineJobs[0];
        if (current.State != "running" && state == "running") return;
        _inlineJobs[0] = current with { State = state, Progress = progress ?? current.Progress,
            Message = message, Result = result ?? current.Result };
    }

    internal void EndInline()
    {
        if (_inlineCancellation != null && _inlineJobs[0].State is ("running" or "cancelling"))
            UpdateInline(_inlineCancellation.IsCancellationRequested ? "cancelled" : "ended");
        _inlineCancellation = null;
        _inlineDestination = null;
        Pump();
        Changed?.Invoke();
    }

    private void EnsureAvailable()
    {
        if (AvailabilityError != null) throw new InvalidOperationException(AvailabilityError);
        if (_suspended) throw new InvalidOperationException("El editor se está cerrando.");
    }

    private void EnsureDestinationFree(string destination, string? except = null)
    {
        if (string.Equals(destination, _inlineDestination, StringComparison.OrdinalIgnoreCase) ||
            _preparing.Contains(destination) || Jobs.Any(job => job.Id != except &&
                (job.State is "prepared" or "queued" or "running" or "cancelling") &&
                string.Equals(destination, job.OutputPath, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("El destino ya está reservado por un trabajo de exportación.");
    }

    private void Pump()
    {
        if (!_armed || _suspended || IsRendering || AvailabilityError != null) return;
        if (_controller.AnalysisWork.Active != null)
        {
            _armed = false;
            return;
        }
        if (Jobs.FirstOrDefault(job => job.State == "queued") is not { } job)
        {
            _armed = false;
            return;
        }

        _activeId = job.Id;
        _progress = 0;
        _activeCancellation = new CancellationTokenSource();
        try
        {
            job = job with { State = "running" };
            Update(job);
            _runTask = RunAsync(job, _activeCancellation.Token);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ReleaseActive();
            ReportStorageError(error);
        }
    }

    private async Task RunAsync(ExportQueueJob job, CancellationToken cancellation)
    {
        var history = new ProjectController.HistoryTarget(job.ProjectId, job.ProjectPath, job.Revision);
        var name = Path.GetFileName(job.OutputPath);
        var activeProgress = new Progress<double>(fraction =>
        {
            if (_activeId != job.Id || Math.Abs(_progress - fraction) < 0.01) return;
            _progress = Math.Clamp(fraction, 0, 1);
            Changed?.Invoke();
        });
        var finished = job;
        ExportQueueFailure? failure = null;
        var historyAction = "Exportar montaje";
        try
        {
            _controller.Transport.Pause();
            await _controller.Prerender.PauseForExportAsync();
            _controller.RecordAction(history, job.Options.Resume ? "Reanudar exportación" : "Iniciar exportación", name);
            var result = await Task.Run(async () =>
            {
                var path = _store!.SnapshotPath(job.Id);
                var project = ProjectStore.LoadTransactional(path, out var report);
                if (!report.IsValid) throw new InvalidDataException("La revisión guardada del trabajo no es válida.");
                return await SequenceExportService.ExportGpuAsync(project, job.OutputPath, path,
                    progress: activeProgress, cancellation: cancellation, options: job.Options);
            }, cancellation);
            finished = job with { State = "completed", Encoder = result.Encoder, ReusedVideoFrames = result.ReusedVideoFrames,
                Inspection = job.Inspection with { Warnings = result.Warnings } };
        }
        catch (OperationCanceledException)
        {
            finished = job with { State = _suspended ? "interrupted" : "cancelled" };
            historyAction = job.Options.Recoverable ? "Pausar exportación" : "Cancelar exportación";
        }
        catch (Exception error)
        {
            finished = job with { State = "failed", Error = error.Message };
            failure = new ExportQueueFailure(Guid.NewGuid().ToString("N"), job.Id, job.Revision, DateTime.UtcNow, error.Message);
            historyAction = "Error de exportación en cola";
        }

        try
        {
            Update(finished with { FinishedUtc = DateTime.UtcNow }, failure);
            if (finished.State == "completed")
            {
                _store!.ReleaseDownloadPins(job.Id);
                if (job.FollowUp is { } requested)
                {
                    var result = _controller.CompleteExport(job.OutputPath, job.ProjectId, job.ProjectPath, requested);
                    Update(Find(job.Id) with { FollowUpResult = result });
                }
            }
            _controller.RecordAction(history, historyAction, failure == null ? name : name + " · " + failure.Error);
            if (failure == null)
                _controller.ReportStatus(finished.State == "completed" ? "Exportación terminada: " + name :
                    finished.State == "interrupted" ? "Exportación interrumpida: " + name : "Exportación cancelada: " + name);
            else
                _controller.Notifications.Add("export-queue:" + failure.EventId, "Error en cola de exportación",
                    name + " · " + failure.Error);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ReportStorageError(error);
        }
        finally
        {
            ReleaseActive();
            Pump();
        }
    }

    private void ReleaseActive()
    {
        _activeId = null;
        _activeCancellation?.Dispose();
        _activeCancellation = null;
        _progress = 0;
        Changed?.Invoke();
    }

    private void Update(ExportQueueJob job, ExportQueueFailure? failure = null)
    {
        var jobs = Jobs.Select(old => old.Id == job.Id ? job : old).ToList();
        Commit(new ExportQueueIndex(jobs, failure == null ? _index.Failures : [.. Failures, failure]));
    }

    private void Commit(ExportQueueIndex next)
    {
        _store!.Save(next);
        _index = next;
        Changed?.Invoke();
    }

    private void ReportStorageError(Exception error)
    {
        _armed = false;
        AvailabilityError = "No se pudo guardar la cola de exportación. " + error.Message;
        _controller.ReportStatus(AvailabilityError);
        Changed?.Invoke();
    }

    private void RemoveSnapshot(string id)
    {
        try { _store?.RemoveSnapshot(id); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { _controller.ReportStatus("No se pudo retirar la copia de la cola. " + error.Message); }
    }

    internal async Task SuspendAsync()
    {
        _suspended = true;
        _armed = false;
        _activeCancellation?.Cancel();
        await _runTask;
        while (_preparing.Count > 0) await Task.Delay(30);
    }

    public void Dispose() => _store?.Dispose();
}

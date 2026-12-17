using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Prometheus.Core.Model;
using Prometheus.Core.Storage;

namespace Prometheus.Client.Services;

internal sealed class WebDownloadStorage(ProjectController controller)
{
    internal sealed record Item(string Id, string AssetId, string Name, string Role, string Path, long Bytes,
        string State, string? Reason, ManagedWebDownload.Receipt? Receipt = null);
    internal sealed record Review(string Id, string ProjectId, string? Path, long Version,
        DateTime CreatedUtc, FileStamp? SavedStamp, Item[] Items);
    internal sealed record FileStamp(long Bytes, long Written, long Created)
    {
        internal static FileStamp? Read(string? path)
        {
            if (path == null) return null;
            var file = new FileInfo(path);
            return file.Exists ? new(file.Length, file.LastWriteTimeUtc.Ticks, file.CreationTimeUtc.Ticks) : null;
        }
    }
    internal sealed record Result(string ItemId, string AssetId, string Path, string State, long RemovedBytes, string? Error);
    internal sealed record Job(string Id, string Kind, string State, int Total, Result[] Results, string? Error = null);

    private readonly HashSet<string> _releasing = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Job> _jobs = new(StringComparer.Ordinal);
    private CancellationTokenSource? _run;
    private string? _activeId;

    internal bool Running => _run != null;
    internal bool IsReleasing(string assetId) => _releasing.Contains(assetId);
    internal Job? Current => _activeId != null ? _jobs[_activeId] : _jobs.Values.LastOrDefault();
    internal Job GetJob(string id) => _jobs.TryGetValue(id, out var value) ? value :
        throw new ArgumentException("Trabajo de almacenamiento no encontrado.");

    internal bool Cancel(string id)
    {
        if (_activeId != id || _run == null) return false;
        _run.Cancel();
        return true;
    }

    internal async Task<Review> ReviewAsync(CancellationToken token)
    {
        var saved = controller.CurrentProjectPath;
        var resource = controller.ResourceProjectPath;
        var savedStamp = FileStamp.Read(saved);
        var version = controller.StateVersion;
        var project = ProjectStore.Clone(controller.CurrentProject);
        var inputs = CaptureProtection();
        var busy = project.Assets.Where(asset => WebMediaService.IsDownloading(asset.Id)).Select(asset => asset.Id).ToHashSet();
        var items = await Task.Run(() =>
        {
            ProjectRecoveryStore.ResolveRelativeMedia(project, resource);
            var protection = OtherReferences(saved, inputs, token);
            return Scan(project, saved, busy, protection, token);
        }, token);
        if (version != controller.StateVersion || saved != controller.CurrentProjectPath ||
            resource != controller.ResourceProjectPath || savedStamp != FileStamp.Read(saved))
            throw new InvalidOperationException("El proyecto cambió durante la revisión de descargas.");
        return new(Guid.NewGuid().ToString("N"), project.Id, saved, version, DateTime.UtcNow, savedStamp, items);
    }

    internal (Job Job, Task Completion) StartRelease(Review review, IReadOnlySet<string> selection)
    {
        if (review.Path == null || review.Version != controller.StateVersion ||
            review.ProjectId != controller.CurrentProject.Id || review.Path != controller.CurrentProjectPath ||
            review.SavedStamp == null || review.SavedStamp != FileStamp.Read(review.Path) ||
            DateTime.UtcNow - review.CreatedUtc > TimeSpan.FromMinutes(15))
            throw new InvalidOperationException("Actualiza la revisión de un proyecto guardado.");
        var items = Select(review, selection, "eligible");
        if (controller.ExportQueue.AvailabilityError != null)
            throw new InvalidOperationException("No se puede comprobar la cola de exportación.");
        if (items.Any(item => WebMediaService.IsDownloading(item.AssetId)))
            throw new InvalidOperationException("Espera a que terminen las descargas seleccionadas.");
        controller.AnalysisWork.EnsureIdle();
        var job = Begin("release", items.Length);
        foreach (var id in items.Select(item => item.AssetId)) _releasing.Add(id);
        return (job, ReleaseAsync(review, items, job));
    }

    internal (Job Job, Task Completion) StartVerify(Review review, IReadOnlySet<string> selection)
    {
        if (review.ProjectId != controller.CurrentProject.Id || review.Path != controller.CurrentProjectPath ||
            review.Version != controller.StateVersion)
            throw new InvalidOperationException("El proyecto cambió desde la revisión.");
        var items = Select(review, selection, "unverified");
        var job = Begin("verify", items.Length);
        return (job, VerifyAsync(review, items, job));
    }

    internal (Job Job, Task Completion) StartRestore(Review review, IReadOnlySet<string> selection)
    {
        if (review.ProjectId != controller.CurrentProject.Id || review.Path != controller.CurrentProjectPath)
            throw new InvalidOperationException("El proyecto cambió desde la revisión.");
        var items = Select(review, selection, "released");
        if (items.Any(item => WebMediaService.IsDownloading(item.AssetId)))
            throw new InvalidOperationException("Espera a que terminen las descargas seleccionadas.");
        var job = Begin("restore", items.Length);
        return (job, RestoreAsync(review.ProjectId, items, job));
    }

    private static Item[] Select(Review review, IReadOnlySet<string> selection, string expected)
    {
        var items = review.Items.Where(item => selection.Contains(item.Id) && item.State == expected).ToArray();
        if (items.Length == 0 || items.Length != selection.Count)
            throw new ArgumentException("La selección contiene archivos que ya no están disponibles para esta acción.");
        return items;
    }

    private Job Begin(string kind, int total)
    {
        if (_run != null) throw new InvalidOperationException("Hay una operación de descargas en curso.");
        _run = new();
        var job = new Job(Guid.NewGuid().ToString("N"), kind, "running", total, []);
        _activeId = job.Id;
        if (_jobs.Count >= 12) _jobs.Remove(_jobs.Keys.First());
        _jobs.Add(job.Id, job);
        return job;
    }

    private async Task ReleaseAsync(Review review, Item[] items, Job job)
    {
        var token = _run!.Token;
        var saved = review.Path!;
        var history = controller.CaptureHistoryTarget();
        var maintenance = false;
        var version = review.Version;
        void ProtectState() { if (version != controller.StateVersion) _run?.Cancel(); }
        var state = "completed";
        string? error = null;
        try
        {
            controller.ExportQueue.BeginStorageMaintenance();
            maintenance = true;
            controller.Transport.Pause();
            await controller.Prerender.PauseForExportAsync();
            token.ThrowIfCancellationRequested();
            if (review.Version != controller.StateVersion || review.SavedStamp != FileStamp.Read(saved))
                throw new InvalidOperationException("El proyecto cambió. Revisa las descargas de nuevo.");

            // The saved revision contains the same URLs, locators and cuts even
            // if the process is interrupted immediately after removing a file.
            if (controller.IsDirty) controller.SaveProjectToPath(saved);
            version = controller.StateVersion;
            controller.StateChanged += ProtectState;
            var project = ProjectStore.Clone(controller.CurrentProject);
            ProjectRecoveryStore.ResolveRelativeMedia(project, saved);
            var savedStamp = FileStamp.Read(saved);
            var inputs = CaptureProtection();
            var guarded = await Task.Run(() =>
            {
                var references = OtherReferences(saved, inputs, token);
                return Scan(project, saved, [], references, token).ToLookup(item => item.Path, ManagedWebDownload.Paths);
            }, token);
            foreach (var item in items)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if (savedStamp == null || savedStamp != FileStamp.Read(saved))
                        throw new InvalidOperationException("El proyecto guardado cambió durante la liberación.");
                    var candidate = guarded[item.Path].SingleOrDefault(current => current.AssetId == item.AssetId &&
                        current.Role == item.Role && current.State == "eligible");
                    if (candidate?.Receipt is not { } receipt || item.Receipt == null ||
                        !ManagedWebDownload.SameDownload(item.Receipt, receipt))
                        throw new IOException("El archivo cambió o ya no es de uso exclusivo.");
                    await Task.Run(() => ManagedWebDownload.ReleaseAsync(item.Path, receipt, token), token);
                    Add(job.Id, new(item.Id, item.AssetId, item.Path, "released", item.Bytes, null));
                }
                catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
                {
                    Add(job.Id, new(item.Id, item.AssetId, item.Path, "skipped", 0, failure.Message));
                }
            }
        }
        catch (OperationCanceledException) { state = "cancelled"; }
        catch (Exception failure) { state = "failed"; error = failure.Message; }
        finally
        {
            controller.StateChanged -= ProtectState;
            if (maintenance) controller.ExportQueue.EndStorageMaintenance();
            _releasing.Clear();
            var removed = _jobs[job.Id].Results.Sum(result => result.RemovedBytes);
            if (removed > 0)
            {
                controller.RecordAction(history, "Liberar descargas recuperables", removed + " bytes");
                if (controller.CurrentProject.Id == review.ProjectId && controller.CurrentProjectPath == saved)
                    controller.MediaAvailabilityChanged();
            }
            Finish(job.Id, state, error);
        }
    }

    private async Task VerifyAsync(Review review, Item[] items, Job job)
    {
        var token = _run!.Token;
        var state = "completed";
        string? error = null;
        try
        {
            foreach (var item in items)
            {
                token.ThrowIfCancellationRequested();
                if (review.ProjectId != controller.CurrentProject.Id || review.Path != controller.CurrentProjectPath)
                    throw new OperationCanceledException();
                try
                {
                    await WebMediaService.VerifyLegacyAsync(controller, item.AssetId, item.Path, item.Role, token);
                    Add(job.Id, new(item.Id, item.AssetId, item.Path, "verified", 0, null));
                }
                catch (Exception failure) when (failure is not OperationCanceledException)
                {
                    Add(job.Id, new(item.Id, item.AssetId, item.Path,
                        WebMediaService.GetState(item.AssetId)?.Stage == "source_changed" ? "source_changed" : "failed",
                        0, failure.Message));
                }
            }
        }
        catch (OperationCanceledException) { state = "cancelled"; }
        catch (Exception failure) { state = "failed"; error = failure.Message; }
        finally { Finish(job.Id, state, error); }
    }

    private async Task RestoreAsync(string projectId, Item[] items, Job job)
    {
        var source = _run!;
        var state = "completed";
        string? error = null;
        try
        {
            foreach (var item in items)
            {
                source.Token.ThrowIfCancellationRequested();
                if (controller.CurrentProject.Id != projectId) throw new OperationCanceledException();
                var asset = controller.CurrentProject.Assets.FirstOrDefault(asset => asset.Id == item.AssetId);
                if (asset == null || !ManagedWebDownload.IsReleased(projectId, asset, item.Path))
                {
                    Add(job.Id, new(item.Id, item.AssetId, item.Path, "skipped", 0, "La referencia ya no está liberada."));
                    continue;
                }
                using var registration = source.Token.Register(() =>
                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        if (ReferenceEquals(source, _run) && WebMediaService.IsDownloading(item.AssetId))
                            WebMediaService.Cancel(item.AssetId);
                    }));
                var variant = item.Role == "preview" ? WebDownloadQuality.Light : WebDownloadQuality.Complete;
                await WebMediaService.ResolveAsync(controller, item.AssetId, quality: variant);
                var current = WebMediaService.GetState(item.AssetId);
                var exists = File.Exists(item.Path);
                Add(job.Id, new(item.Id, item.AssetId, item.Path, exists ? "restored" : current?.Stage ?? "failed",
                    0, exists ? null : current?.Message ?? "La descarga no se pudo restaurar."));
            }
        }
        catch (OperationCanceledException) { state = "cancelled"; }
        catch (Exception failure) { state = "failed"; error = failure.Message; }
        finally { Finish(job.Id, source.IsCancellationRequested ? "cancelled" : state, error); }
    }

    private void Add(string id, Result result)
    {
        var job = _jobs[id];
        _jobs[id] = job with { Results = [.. job.Results, result] };
    }

    private void Finish(string id, string state, string? error)
    {
        var job = _jobs[id];
        var partial = job.Results.Any(result => result.State is not ("released" or "restored" or "verified"));
        _jobs[id] = job with { State = state == "completed" && partial ? "partial" : state, Error = error };
        _activeId = null;
        _run!.Dispose();
        _run = null;
    }

    private sealed record Protection(string[] Recent, string[] Queue, string OwnRecovery, bool CanVerify);
    private readonly record struct ReferencedFiles(HashSet<string> Paths, bool CanVerify);

    private Protection CaptureProtection() =>
        new(controller.RecentProjects.ToArray(), controller.ExportQueue.DownloadProtectionSnapshots(), controller.OwnRecoveryPath,
            controller.ExportQueue.AvailabilityError == null);

    private static ReferencedFiles OtherReferences(string? saved, Protection protection, CancellationToken token)
    {
        var paths = new HashSet<string>(ManagedWebDownload.Paths);
        if (saved == null || !protection.CanVerify) return new(paths, false);
        try
        {
            var adjacent = Directory.EnumerateFiles(Path.GetDirectoryName(saved)!, "*" + ProjectStorage.ProjectExtension);
            var recovery = new ProjectRecoveryStore().List(includeActive: true).Select(entry => entry.FilePath);
            var other = protection.Recent.Concat(adjacent).Concat(protection.Queue).Concat(recovery)
                .Where(path => !ManagedWebDownload.Paths.Equals(path, saved) &&
                    !ManagedWebDownload.Paths.Equals(path, protection.OwnRecovery)).Distinct(ManagedWebDownload.Paths);
            foreach (var file in other)
            {
                token.ThrowIfCancellationRequested();
                if (!File.Exists(file) && !protection.Queue.Contains(file, ManagedWebDownload.Paths)) continue;
                var project = ProjectStore.Deserialize(File.ReadAllText(file));
                ProjectRecoveryStore.ResolveRelativeMedia(project, file);
                paths.UnionWith(ManagedWebDownload.References(project));
            }
            return new(paths, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or
            ArgumentException or JsonException)
        { return new(paths, false); }
    }

    private static Item[] Scan(Project project, string? saved, HashSet<string> downloading, ReferencedFiles protection,
        CancellationToken token)
    {
        var counts = ManagedWebDownload.References(project).GroupBy(path => path, ManagedWebDownload.Paths)
            .ToDictionary(group => group.Key, group => group.Count(), ManagedWebDownload.Paths);
        var items = new List<Item>();
        foreach (var asset in project.Assets.Where(asset => asset.Source.Kind == "web"))
        foreach (var rep in asset.Representations.Where(rep => rep.Role is "final" or "preview"))
        {
            token.ThrowIfCancellationRequested();
            var path = rep.Locator.Path;
            if (!Path.IsPathFullyQualified(path)) continue;
            path = Path.GetFullPath(path);
            var receipt = ManagedWebDownload.For(project.Id, asset, rep, saved);
            var id = asset.Id + ":" + rep.Role + ":" + path;
            var online = File.Exists(path);
            var issue = protectedReason();
            var state = !online && receipt?.ReleasedHash != null ? "released" : !online ? "offline" :
                issue != null ? "protected" : receipt == null ? "unverified" : "eligible";
            items.Add(new(id, asset.Id, asset.Name, rep.Role, path, receipt?.Length ?? rep.SizeBytes ?? 0,
                state, state == "released" ? null : issue, receipt));

            string? protectedReason()
            {
                if (!online) return "Archivo sin conexión.";
                if (saved == null || !ManagedWebDownload.InWebFolder(path, saved)) return "Archivo externo a la carpeta web del proyecto.";
                if (receipt == null && File.Exists(ManagedWebDownload.ReceiptPath(path)))
                    return "El comprobante existente pertenece a otra referencia o no se puede verificar.";
                if (!WebMediaService.TryUrl(asset.Source.Uri, out _)) return "Falta un enlace HTTP o HTTPS recuperable.";
                if (!protection.CanVerify) return "No se pudieron comprobar todas las referencias de otros proyectos o trabajos.";
                if (receipt != null && ManagedWebDownload.Protected(receipt) ||
                    protection.Paths.Contains(path) || counts.GetValueOrDefault(path) != 1)
                    return "El archivo está compartido con otro medio, proyecto, recuperación o trabajo de exportación.";
                if (downloading.Contains(asset.Id)) return "La descarga tiene trabajo activo.";
                if (receipt != null && !ManagedWebDownload.MatchesFile(path, receipt)) return "El archivo local cambió desde la descarga.";
                return null;
            }
        }
        return items.OrderByDescending(item => item.Bytes).ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }
}

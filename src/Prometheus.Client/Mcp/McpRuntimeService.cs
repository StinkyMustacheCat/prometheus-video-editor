using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Prometheus.Client.Services;
using Prometheus.Core.Model;
using Prometheus.Core.Storage;
using Prometheus.Core.Timeline;

namespace Prometheus.Client.Mcp;

internal sealed class McpRuntimeService(ProjectController controller)
{
    private sealed record StorageReview(string Id, long Version, string? Path, PrerenderSettings Settings,
        StorageInventory Inventory, StorageRoots Roots, DateTime Expires);
    private StorageReview? _review;
    private WebDownloadStorage.Review? _downloadReview;

    internal async Task<object> ExecuteAsync(JsonElement args, CancellationToken token)
    {
        var op = McpJson.String(args, "operation");
        switch (op)
        {
            case "prerender_status":
                if (McpJson.String(args, "job_id") is { } requested)
                    return DescribeJob(controller.Prerender.FindJob(requested) ??
                        throw new ArgumentException("Trabajo de prerender no encontrado."));
                return Prerender();
            case "prerender_stop":
                if (McpJson.String(args, "job_id") is { } stopping &&
                    (!controller.Prerender.Busy || controller.Prerender.LastJob?.Id != stopping))
                    throw new InvalidOperationException("Ese trabajo de prerender ya no está activo.");
                controller.Prerender.Stop();
                return Prerender();
            case "prerender_start":
                var ids = args.TryGetProperty("clip_ids", out _) ? McpMediaManagement.ReadIds(args, "clip_ids") : [];
                if (ids.Any(id => controller.CurrentProject.ActiveSequence?.Clips.All(clip => clip.Id != id) != false))
                    throw new ArgumentException("Medio no encontrado en el montaje activo.");
                var scope = McpJson.String(args, "scope") ?? "editor";
                var active = controller.CurrentProject.ActiveSequence;
                if (scope is not ("editor" or "all" or "marked" or "selection") || scope == "selection" && ids.Length == 0 ||
                    scope == "marked" && !(active?.MarkInSeconds is { } start && active.MarkOutSeconds is { } end && end > start))
                    throw new ArgumentException("Indica un alcance válido, con selección o marcas cuando corresponda.");
                var jobId = await controller.Prerender.StartManualAsync(McpJson.Bool(args, "heavy_only"), ids, scope);
                return new { started = jobId != null, job_id = jobId, current = Prerender() };
            case "prerender_settings":
                UpdatePrerender(args);
                controller.RecordAction("Ajustar prerender");
                return Prerender();
            case "storage_inventory": return await InventoryAsync(args, token);
            case "storage_clean": return await CleanAsync(args, token);
            case "web_storage_review":
                return await ReviewDownloadsAsync(args, token);
            case "web_storage_release":
            case "web_storage_verify":
            case "web_storage_restore":
                var review = _downloadReview;
                if (review == null || review.Id != McpJson.String(args, "plan_id"))
                    throw new ArgumentException("Consulta web_storage_review y confirma con su plan_id.");
                var selection = McpMediaManagement.ReadIds(args, "entry_ids").ToHashSet(StringComparer.Ordinal);
                var work = op switch
                {
                    "web_storage_release" => controller.WebDownloads.StartRelease(review, selection),
                    "web_storage_verify" => controller.WebDownloads.StartVerify(review, selection),
                    _ => controller.WebDownloads.StartRestore(review, selection)
                };
                _downloadReview = null;
                return DescribeDownloadJob(work.Job);
            case "web_storage_status":
                var id = McpJson.String(args, "job_id");
                var job = id == null ? controller.WebDownloads.Current : controller.WebDownloads.GetJob(id);
                return job == null ? new { job = (object?)null } : DescribeDownloadJob(job);
            case "web_storage_cancel":
                var cancelled = McpJson.String(args, "job_id") ?? throw new ArgumentException("Falta job_id.");
                return new { job_id = cancelled, cancellation_requested = controller.WebDownloads.Cancel(cancelled) };
            case "transcript_export":
                var documentId = McpJson.String(args, "document_id") ?? throw new ArgumentException("Falta document_id.");
                var sequenceId = McpJson.String(args, "sequence_id") ?? controller.CurrentProject.ActiveSequenceId;
                var document = controller.CurrentProject.Sequences.SingleOrDefault(item => item.Id == sequenceId)?
                    .Transcriptions.SingleOrDefault(item => item.Id == documentId) ?? throw new ArgumentException("Transcripción no encontrada.");
                var content = TranscriptOperations.ToWordline(document);
                var file = McpJson.String(args, "output_path");
                if (file == null) return new { document_id = documentId, content };
                if (!Path.IsPathFullyQualified(file) || !Path.GetExtension(file).Equals(".txt", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Indica una ruta .txt absoluta.");
                using (var stream = new FileStream(file, FileMode.CreateNew))
                using (var writer = new StreamWriter(stream))
                    await writer.WriteAsync(content.AsMemory(), token);
                controller.RecordAction("Guardar transcripción Wordline", file);
                return new { document_id = documentId, output_path = file, words = document.Words.Count };
            case "processing_status": return ProcessingService.Describe();
            case "processing_settings":
                var settings = ProcessingService.GetSettings();
                if (args.TryGetProperty("cpu_threads", out _))
                {
                    settings.CpuThreads = McpJson.Int(args, "cpu_threads", -1);
                    if (settings.CpuThreads is < 0 or > 64) throw new ArgumentException("cpu_threads debe estar entre 0 y 64.");
                }
                if (McpJson.String(args, "function") is { } name)
                {
                    var function = Function(name);
                    if (function == ProcessingFunction.Graphics) throw new ArgumentException("El compositor usa el adaptador detectado.");
                    var backend = McpJson.String(args, "backend") ?? throw new ArgumentException("Falta backend.");
                    settings.Functions[function.ToString()] = new(backend, McpJson.String(args, "adapter_key"));
                    if (backend != "auto" || settings.Functions[function.ToString()].AdapterKey != null)
                        ProcessingService.Evaluate(function, ProcessingService.Hardware, ProcessingService.Installed(), settings);
                }
                ProcessingService.Save(settings);
                controller.RecordAction("Ajustar procesamiento");
                return ProcessingService.Describe();
            case "processing_test":
                var target = Function(McpJson.String(args, "function") ?? nameof(ProcessingFunction.Graphics));
                if (target != ProcessingFunction.Graphics)
                    return new { mode = "capability_check", choice = ProcessingService.Resolve(target),
                        last_execution = ProcessingService.LastExecution(target) };
                if (controller.Transport.IsPlaying) throw new InvalidOperationException("Pausa la reproducción antes de probar el compositor.");
                var result = await Task.Run(() => PreviewPerformanceTest.Run(ProcessingService.Hardware.CompositionLuid, null, token), token);
                return new { mode = "benchmark", result };
            case "processing_diagnostics":
                var data = ProcessingService.Describe();
                if (McpJson.String(args, "output_path") is { } output)
                {
                    if (!Path.IsPathFullyQualified(output) || !Path.GetExtension(output).Equals(".json", StringComparison.OrdinalIgnoreCase))
                        throw new ArgumentException("Indica una ruta .json absoluta.");
                    var json = JsonSerializer.SerializeToUtf8Bytes(data, new JsonSerializerOptions { WriteIndented = true });
                    using var stream = new FileStream(output, FileMode.CreateNew);
                    await stream.WriteAsync(json, token);
                }
                return new { output_path = McpJson.String(args, "output_path"), diagnostics = data };
            default: throw new ArgumentException("Operación de procesamiento desconocida: " + op);
        }
    }

    internal async Task<object> ReviewDownloadsAsync(JsonElement args, CancellationToken token)
    {
        _downloadReview = await controller.WebDownloads.ReviewAsync(token);
        return DescribeDownloadReview(_downloadReview, args);
    }

    private static object DescribeDownloadReview(WebDownloadStorage.Review review, JsonElement args)
    {
        var offset = Math.Max(0, McpJson.Int(args, "offset", 0));
        var limit = Math.Clamp(McpJson.Int(args, "limit", 100), 1, 500);
        return new { plan_id = review.Id, project_id = review.ProjectId, project_path = review.Path,
            total = review.Items.Length, offset, limit,
            eligible_bytes = review.Items.Where(item => item.State == "eligible").Sum(item => item.Bytes),
            entries = review.Items.Skip(offset).Take(limit).Select(item => new
            {
                entry_id = item.Id, asset_id = item.AssetId, name = item.Name, role = item.Role,
                path = item.Path, bytes = item.Bytes, state = item.State, reason = item.Reason
            }).ToArray() };
    }

    private static object DescribeDownloadJob(WebDownloadStorage.Job job) =>
        new { job_id = job.Id, kind = job.Kind, state = job.State, total = job.Total, completed = job.Results.Length,
            removed_bytes = job.Results.Sum(result => result.RemovedBytes), error = job.Error,
            results = job.Results.Select(result => new
            {
                entry_id = result.ItemId, asset_id = result.AssetId, path = result.Path, state = result.State,
                removed_bytes = result.RemovedBytes, error = result.Error
            }).ToArray() };

    private static object DescribeJob(PrerenderController.Job job) =>
        new { job_id = job.Id, project_id = job.ProjectId, sequence_id = job.SequenceId, automatic = job.Automatic,
            state = job.State, completed = job.Completed, total = job.Total, blocked = job.Blocked, error = job.Error,
            ready_through_seconds = job.ReadyThrough };

    private object Prerender()
    {
        var renderer = controller.Prerender;
        var sequence = controller.CurrentProject.ActiveSequence;

        return new
        {
            busy = renderer.Busy, editing_locked = renderer.ManualEditLocked, can_start = renderer.CanStartManual, settings = renderer.Settings,
            job = renderer.LastJob is { } job ? DescribeJob(job) : null, sequence_id = sequence?.Id,
            bars = renderer.Bars.Select(bar => new
            {
                start_seconds = bar.Span.Start, end_seconds = bar.Span.End, heavy = bar.Span.Heavy,
                ready = bar.Ready, covering_clip_id = bar.Span.CoveringClipId, visible_clip_ids = bar.Span.VisibleClipIds,
                blocking_media = bar.BlockingWarnings.Select(warning => new
                {
                    clip_id = warning.ClipId, name = warning.ClipName, reason = warning.Substitution,
                    start_seconds = warning.StartSeconds, end_seconds = warning.EndSeconds
                }).ToArray()
            }).ToArray()
        };
    }

    private void UpdatePrerender(JsonElement args)
    {
        var prior = controller.Prerender.Settings;
        var format = McpJson.String(args, "format") switch
        {
            null => prior.Format,
            "mp4" => ExportFormat.Mp4,
            "prores4444" => ExportFormat.ProRes4444,
            _ => throw new ArgumentException("format debe ser mp4 o prores4444.")
        };
        var encoder = McpJson.String(args, "encoder") switch
        {
            null => prior.Encoder,
            "auto" => ExportEncoder.Automatic,
            "cpu" => ExportEncoder.Cpu,
            "gpu" => ExportEncoder.Gpu,
            _ => throw new ArgumentException("encoder debe ser auto, cpu o gpu.")
        };
        var settings = prior with
        {
            Format = format, Encoder = encoder, Enabled = McpJson.Bool(args, "enabled", prior.Enabled),
            Automatic = McpJson.Bool(args, "automatic", prior.Automatic),
            PausedForStorage = McpJson.Bool(args, "paused_for_storage", prior.PausedForStorage),
            ShortEdge = McpJson.Int(args, "short_edge", prior.ShortEdge),
            VideoMbps = McpJson.Int(args, "video_mbps", prior.VideoMbps),
            DiskMiB = McpJson.Int(args, "disk_mib", prior.DiskMiB),
            IdleSeconds = McpJson.Int(args, "idle_seconds", prior.IdleSeconds)
        };
        if (settings.ShortEdge != 0 && !CanvasResolutions.Levels.Contains(settings.ShortEdge) ||
            settings.VideoMbps is < 0 or > 100 || settings.DiskMiB is < 128 or > 32768 || settings.IdleSeconds is < 1 or > 60)
            throw new ArgumentException("Los ajustes de prerender están fuera del rango admitido.");
        if (prior != settings) controller.Prerender.Apply(settings);
    }

    private async Task<object> InventoryAsync(JsonElement args, CancellationToken token)
    {
        var project = ProjectStore.Clone(controller.CurrentProject);
        var version = controller.StateVersion;
        var savedPath = controller.CurrentProjectPath;
        var path = controller.ResourceProjectPath;
        var settings = controller.Prerender.Settings;
        var queue = controller.ExportQueue;
        var exports = queue.Jobs.Where(job => job.ProjectId == project.Id).Select(job => job.OutputPath).ToArray();
        var files = queue.SnapshotFiles(project.Id);
        var roots = StorageRoots.Current;
        var inventory = await Task.Run(() =>
        {
            var recoveries = new ProjectRecoveryStore().List(savedPath, includeActive: true)
                .Where(entry => entry.ProjectId == project.Id || savedPath != null && entry.OriginalPath == savedPath)
                .Select(entry => entry.FilePath).ToArray();
            return StorageInventory.Scan(project, path, settings, exports, files, recoveries, roots, token);
        }, token);
        _review = new(Guid.NewGuid().ToString("N"), version, path, settings, inventory, roots, DateTime.UtcNow.AddMinutes(15));
        var offset = Math.Max(0, McpJson.Int(args, "offset", 0));
        var limit = Math.Clamp(McpJson.Int(args, "limit", 100), 1, 500);
        return new { plan_id = _review.Id, inventory.FreeSpace, inventory.Skipped, total = inventory.Entries.Count,
            categories = inventory.Entries.GroupBy(item => item.Category).Select(group => new
            {
                category = group.Key.ToString(), bytes = group.Sum(item => item.Bytes),
                removable_bytes = group.Where(item => item.Removable).Sum(item => item.Bytes)
            }).ToArray(),
            entries = inventory.Entries.Skip(offset).Take(limit).Select(item => new
                { path = item.Path, category = item.Category.ToString(), bytes = item.Bytes, removable = item.Removable }).ToArray() };
    }

    private async Task<object> CleanAsync(JsonElement args, CancellationToken token)
    {
        if (_review is not { } review || review.Id != McpJson.String(args, "plan_id") || !Current(review))
            throw new InvalidOperationException("El inventario caducó. Consulta storage_inventory y revisa de nuevo.");
        var categories = McpMediaManagement.ReadIds(args, "categories");
        var allowed = review.Inventory.Entries.Where(item => item.Removable).Select(item => item.Category).Distinct().ToArray();
        var selection = allowed.Where(category => categories.Contains(category.ToString(), StringComparer.OrdinalIgnoreCase)).ToHashSet();
        if (selection.Count != categories.Length) throw new ArgumentException("Hay categorías sin archivos regenerables en el plan.");
        controller.ExportQueue.BeginStorageMaintenance();
        try
        {
            controller.Transport.Pause();
            await controller.Prerender.PauseForExportAsync();
            if (!Current(review)) throw new InvalidOperationException("El proyecto cambió. Repite el inventario.");
            _review = null;
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            void CheckState() { if (!Current(review)) cancellation.Cancel(); }
            controller.StateChanged += CheckState;
            StorageInventory.CleanResult result;
            try { result = await Task.Run(() => review.Inventory.Clean(selection, review.Roots.Prerender, cancellation.Token)); }
            finally { controller.StateChanged -= CheckState; }
            if (result.RemovedCurrentPrerender && McpJson.Bool(args, "pause_after", true))
                controller.Prerender.SetStoragePause(true);
            controller.RecordAction("Limpiar caché regenerable", result.RemovedBytes + " bytes");
            return new { result.Deleted, result.Skipped, removed_bytes = result.RemovedBytes,
                free_delta = result.FreeDelta, paused_for_storage = controller.Prerender.Settings.PausedForStorage };
        }
        finally { controller.ExportQueue.EndStorageMaintenance(); controller.Prerender.Refresh(); }
    }



    private bool Current(StorageReview review) => review.Expires >= DateTime.UtcNow &&
        review.Version == controller.StateVersion && review.Path == controller.ResourceProjectPath &&
        review.Settings == controller.Prerender.Settings && review.Roots == StorageRoots.Current;

    private static ProcessingFunction Function(string name) =>
        Enum.GetNames<ProcessingFunction>().Contains(name, StringComparer.OrdinalIgnoreCase)
            ? Enum.Parse<ProcessingFunction>(name, true) : throw new ArgumentException("Función de procesamiento desconocida.");
}

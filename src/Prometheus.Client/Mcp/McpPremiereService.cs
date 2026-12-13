using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Prometheus.Client.Services;
using Prometheus.Core.Model;
using Prometheus.Core.Preflight;
using Prometheus.Core.Storage;

namespace Prometheus.Client.Mcp;

internal sealed class McpPremiereService(ProjectController controller)
{
    private readonly Dictionary<string, Job> _jobs = new();
    private Job? _active;
    public bool IsExporting => _active != null;

    private sealed class Job(Project project, int[] indexes, string path)
    {
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public string ProjectId { get; } = project.Id;
        public int Revision { get; } = project.Revision;
        public string[] Montages { get; } = indexes.Select(index => project.Sequences[index].Name).ToArray();
        public string Path { get; } = path;
        public CancellationTokenSource Cancellation { get; } = new();
        public Task Work { get; set; } = Task.CompletedTask;
        public Task? Cancelling { get; set; }
        public string State { get; set; } = "running";
        public string Stage { get; set; } = "Preparando entrega para Premiere…";
        public string? Error { get; set; }
        public string? EventId { get; set; }
        public PremiereDeliveryResult? Result { get; set; }
    }

    public async Task<object> ExecuteAsync(JsonElement args, CancellationToken cancellation) =>
        McpJson.String(args, "operation") switch
        {
            "inspect" => await Task.Run(() => Inspect(args), cancellation),
            "import" => await ImportAsync(args, cancellation),
            "export" => Start(args),
            "status" => Describe(Find(args)),
            "cancel" => Cancel(Find(args)),
            _ => throw new ArgumentException("operation debe ser inspect, import, export, status o cancel.")
        };

    public Task CancelActiveAsync()
    {
        if (_active is not { } job) return Task.CompletedTask;
        Cancel(job);
        return job.Work;
    }

    private static object Inspect(JsonElement args)
    {
        var path = RequiredPath(args, "file_path");
        var document = PremiereImportService.Read(path);
        var indexes = SequenceIndexes(args) ?? document.RecommendedIndexes;
        var result = document.Convert(indexes);
        ProjectRecoveryStore.ResolveRelativeMedia(result.Project, path);
        var audit = PreflightAuditor.Audit(result.Project, Path.GetDirectoryName(path), autoPurgeOrphans: false);
        return new
        {
            file_path = path, format = Format(path), inspected_indexes = indexes.Distinct().Order().ToArray(),
            recommended_indexes = document.RecommendedIndexes,
            sequences = document.Choices.Select((choice, index) => new
            {
                index, name = choice.Name, used_by = choice.UsedBy, is_nested = choice.UsedBy.Count > 0
            }).ToArray(),
            warnings = result.Warnings, missing_assets = Missing(audit)
        };
    }

    private async Task<object> ImportAsync(JsonElement args, CancellationToken cancellation)
    {
        VerifyProject(args);
        var path = RequiredPath(args, "file_path");
        var indexes = SequenceIndexes(args);
        var (result, audit, recovered) = await controller.ImportPremiereWithoutDialogAsync(path, indexes,
            McpJson.Bool(args, "discard_unsaved"), cancellation);
        return new
        {
            file_path = path, format = Format(path), project_id = result.Project.Id, revision = result.Project.Revision,
            dirty = controller.IsDirty, recovered_assets = recovered, missing_assets = Missing(audit), warnings = result.Warnings,
            sequences = result.Project.Sequences.Select(sequence => new { id = sequence.Id, name = sequence.Name,
                clip_count = sequence.Clips.Count, marker_count = sequence.Markers.Count }).ToArray()
        };
    }

    private object Start(JsonElement args)
    {
        VerifyProject(args);
        var path = RequiredPath(args, "output_path");
        var format = Format(path);
        var overwrite = McpJson.Bool(args, "overwrite");
        if (!overwrite && File.Exists(path))
            throw new IOException("El archivo de salida ya existe. Elige otro destino o indica overwrite.");
        var source = controller.CurrentProject;
        var ids = Selection(args, "sequence_ids", item => item.ValueKind == JsonValueKind.String &&
            item.GetString() is { Length: > 0 } id ? id : throw new ArgumentException("sequence_ids debe contener IDs de montaje."));
        ids ??= [source.ActiveSequenceId ?? throw new InvalidOperationException("No hay montaje activo.")];
        var indexes = ids.Select(id => source.Sequences.FindIndex(sequence => sequence.Id == id)).Distinct().Order().ToArray();
        if (indexes[0] < 0) throw new ArgumentException("Uno de los montajes ya no existe. Consulta get_state con scope project.");
        var transitions = McpJson.String(args, "transitions") switch
        {
            null or "keep_and_render" => PremiereTransitionDelivery.KeepAndRender,
            "keep" => PremiereTransitionDelivery.Keep,
            "cuts" => PremiereTransitionDelivery.Cuts,
            "render" => PremiereTransitionDelivery.Render,
            _ => throw new ArgumentException("transitions debe ser keep_and_render, keep, cuts o render.")
        };
        var nested = McpJson.String(args, "nested") switch
        {
            null or "editable" => false,
            "render" => true,
            _ => throw new ArgumentException("nested debe ser editable o render.")
        };
        var subtitles = McpJson.Bool(args, "subtitles");
        if (subtitles && format != "xml") throw new ArgumentException("La opción subtitles crea archivos SRT al exportar XML.");
        var options = new PremiereDeliveryOptions(transitions, McpJson.Bool(args, "render_mgt", true), nested,
            subtitles, McpJson.Bool(args, "collect_media"));
        var project = ProjectStore.Clone(source);
        var sourcePath = controller.ResourceProjectPath;
        if (string.Equals(path, sourcePath, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Elige un destino distinto del proyecto de origen.");
        controller.ExportQueue.BeginInline(path);
        if (_jobs.Count >= 32) _jobs.Remove(_jobs.Keys.First());
        var job = new Job(project, indexes, path);
        _jobs.Add(job.Id, job);
        _active = job;
        job.Work = RunAsync(job, project, sourcePath, indexes, options, overwrite);
        return Describe(job);
    }

    private async Task RunAsync(Job job, Project project, string? sourcePath, int[] indexes,
        PremiereDeliveryOptions options, bool overwrite)
    {
        try
        {
            await controller.Prerender.PauseForExportAsync();
            controller.Transport.Pause();
            var progress = new Progress<string>(stage => { if (job.State == "running") job.Stage = stage; });
            job.Result = await Task.Run(() => PremiereDeliveryService.WriteAsync(project, sourcePath, job.Path,
                indexes, options, progress, job.Cancellation.Token, overwrite));
            job.State = "completed";
            job.Stage = "Entrega terminada";
        }
        catch (OperationCanceledException) when (job.Cancellation.IsCancellationRequested)
        {
            job.State = "cancelled";
            job.Stage = "Entrega cancelada";
        }
        catch (Exception error)
        {
            job.State = "failed";
            job.Error = error.Message;
            var failure = new ExportQueueFailure(Guid.NewGuid().ToString("N"), job.Id, job.Revision, DateTime.UtcNow, error.Message, job.Path);
            job.EventId = failure.EventId;
            controller.ExportQueue.AddPremiereFailure(failure);
            if (controller.CurrentProject.Id == job.ProjectId)
                controller.ReportNotice("premiere:" + failure.EventId, "Error en entrega para Premiere",
                    Path.GetFileName(job.Path) + " · " + error.Message);
        }
        finally
        {
            try { if (job.Cancelling != null) await job.Cancelling; }
            finally
            {
                job.Cancellation.Dispose();
                _active = null;
                controller.ExportQueue.EndInline();
            }
        }
    }

    private void VerifyProject(JsonElement args)
    {
        var current = controller.CurrentProject;
        if ((args.TryGetProperty("expected_project_id", out _) &&
                McpJson.String(args, "expected_project_id") != current.Id) ||
            (args.TryGetProperty("expected_revision", out _) &&
                McpJson.Int(args, "expected_revision", -1) != current.Revision))
            throw new InvalidOperationException("El proyecto o su revisión cambió. Consulta get_state.");
    }

    private Job Find(JsonElement args) =>
        _jobs.TryGetValue(McpJson.String(args, "job_id") ?? "", out var job) ? job :
        throw new ArgumentException("Indica el job_id de una entrega de esta sesión.");

    private static object Cancel(Job job)
    {
        if (job.State == "running")
        {
            job.State = "cancelling";
            job.Stage = "Cancelando entrega…";
            job.Cancelling = job.Cancellation.CancelAsync();
        }
        return Describe(job);
    }

    private static object Describe(Job job) => new
    {
        job_id = job.Id, state = job.State, stage = job.Stage, project_id = job.ProjectId, revision = job.Revision,
        output_path = job.Path, montages = job.Montages, project_files = job.Result?.Projects ?? [],
        subtitle_files = job.Result?.Subtitles ?? [], media_folder = job.Result?.MediaFolder,
        warnings = job.Result?.Warnings ?? [], error = job.Error, event_id = job.EventId
    };

    private static object[] Missing(PreflightReport audit) => audit.MissingAssets.Select(asset => new
    {
        asset_id = asset.AssetId, name = asset.AssetName, expected_path = asset.ExpectedPath, kind = asset.Kind
    }).ToArray();

    private static int[]? SequenceIndexes(JsonElement args) =>
        Selection(args, "sequence_indexes", item => item.ValueKind == JsonValueKind.Number &&
            item.TryGetInt32(out var index) && index >= 0 ? index :
            throw new ArgumentException("sequence_indexes contiene un índice inválido."));

    private static T[]? Selection<T>(JsonElement args, string key, Func<JsonElement, T> read)
    {
        if (!args.TryGetProperty(key, out var selected)) return null;
        if (selected.ValueKind != JsonValueKind.Array || selected.GetArrayLength() == 0)
            throw new ArgumentException($"{key} debe contener al menos un montaje.");
        return selected.EnumerateArray().Select(read).ToArray();
    }

    private static string RequiredPath(JsonElement args, string key) =>
        McpJson.String(args, key) is { } path && Path.IsPathFullyQualified(path) ? Path.GetFullPath(path) :
            throw new ArgumentException($"Indica {key} como ruta absoluta.");

    private static string Format(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".xml" => "xml", ".prproj" => "prproj",
        _ => throw new ArgumentException("El archivo debe terminar en .xml o .prproj.")
    };
}

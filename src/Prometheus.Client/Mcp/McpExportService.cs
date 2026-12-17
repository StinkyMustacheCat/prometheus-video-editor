using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Prometheus.Client.Services;
using Prometheus.Core.Model;
using Prometheus.Core.Storage;

namespace Prometheus.Client.Mcp;

internal sealed class McpExportService(ProjectController controller, McpRuntimeService runtime)
{
    private ExportQueueService Queue => controller.ExportQueue;

    public async Task<object> ExecuteAsync(JsonElement args, CancellationToken cancellation = default) =>
        (McpJson.String(args, "operation") ?? "preflight") switch
        {
            "preflight" => await PreflightAsync(args, cancellation),
            "preview" => await PreviewAsync(args, cancellation),
            "reveal_output" => OpenCompleted(args, reveal: true),
            "play_output" => OpenCompleted(args, reveal: false),
            "review_cleanup" => await ReviewCleanupAsync(args, cancellation),
            "prepare" => await PrepareAsync(args, start: false, resume: false, cancellation),
            "start" => await StartWithNoticeAsync(args, resume: false, cancellation),
            "resume" => await StartWithNoticeAsync(args, resume: true, cancellation),
            "list" => List(args),
            "run_queue" => new { queued = Queue.StartPrepared() },
            "status" => Queue.FindInline(JobId(args)) is { } inline ? DescribeInline(inline) : Describe(Queue.Find(JobId(args))),
            "retry" => Describe(Queue.Retry(JobId(args))),
            "cancel" => Queue.FindInline(JobId(args)) != null ? DescribeInline(Queue.CancelInline(JobId(args))) : Describe(Queue.Cancel(JobId(args))),
            "remove" => Remove(args),
            "failures" => FailureList(),
            "ack_failure" => new { acknowledged = Queue.Acknowledge(McpJson.String(args, "event_id")
                ?? throw new ArgumentException("Falta event_id.")) },
            _ => throw new ArgumentException("Operación de exportación desconocida.")
        };

    private static object DescribeInline(ExportQueueService.InlineJob job) => new
    {
        job_id = job.JobId, project_id = job.ProjectId, sequence_id = job.SequenceId, kind = job.Kind,
        output_path = job.OutputPath, state = job.State, progress = job.Progress, message = job.Message,
        result = job.Result, origin = "editor",
        start_seconds = job.Range?.StartSeconds, end_seconds = job.Range?.EndSeconds,
        allow_offline = job.Options?.AllowOffline, recoverable = job.Options?.Recoverable,
        after_export = FollowUpState(job.FollowUp, job.FollowUpResult)
    };

    private async Task<object> PreviewAsync(JsonElement args, CancellationToken token)
    {
        var project = ProjectStore.Clone(controller.CurrentProject);
        var path = controller.ResourceProjectPath;
        var options = Options(args, project.ActiveSequence);
        var output = McpJson.String(args, "output_path");
        var source = new ExportPreviewSource(project, path);
        var recovery = output == null || options.Format != ExportFormat.Mp4 ? null :
            await Task.Run(() => RecoverableExport.Find(output), token);
        ExportTimeRange range;
        if (recovery != null)
        {
            source = await Task.Run(() => RecoverableExport.ReadPreview(recovery), token);
            options = recovery.Options;
            range = new(recovery.StartSeconds, recovery.EndSeconds);
        }
        else range = ExportTimeRange.Resolve(project.ActiveSequence, options.UseMarkedRange, options.Range);

        var sequence = source.Project.ActiveSequence ?? throw new InvalidOperationException("No hay montaje activo.");
        if (options.Format == ExportFormat.Wav) throw new InvalidOperationException("La salida WAV solo contiene audio.");
        if (range.StartSeconds < 0 || range.EndSeconds > sequence.DurationSeconds + .001 || range.DurationSeconds <= 0)
            throw new ArgumentException("El rango de exportación está vacío o no es válido.");
        var time = args.TryGetProperty("at_seconds", out _) ? McpJson.Number(args, "at_seconds") : range.StartSeconds;
        var frame = range.FrameAt(time, Math.Max(1, sequence.Fps.Seconds));
        var framePath = McpJson.String(args, "frame_path") ?? throw new ArgumentException("Falta frame_path.");
        var size = await ExportPreview.SaveAsync(source, frame, framePath, McpJson.Bool(args, "overwrite"), token);
        return new { frame_path = framePath, width = size.Width, height = size.Height, at_seconds = frame,
            start_seconds = range.StartSeconds, end_seconds = range.EndSeconds,
            saved_revision = recovery != null, project_id = source.Project.Id, revision = source.Project.Revision };
    }

    private (string Path, string ProjectId, string? ProjectPath) Completed(JsonElement args)
    {
        var id = JobId(args);
        if (Queue.FindInline(id) is { } direct)
        {
            if (direct.State == "completed" && direct.Kind != "premiere")
                return (direct.OutputPath, direct.ProjectId, direct.ProjectPath);
        }
        else if (Queue.Find(id) is { State: "completed" } job)
            return (job.OutputPath, job.ProjectId, job.ProjectPath);
        throw new InvalidOperationException("Se requiere una exportación de vídeo o audio terminada.");
    }

    private object OpenCompleted(JsonElement args, bool reveal)
    {
        var (path, _, _) = Completed(args);
        var result = ExportFollowUpActions.Run(path, new(Reveal: reveal, Play: !reveal), false);
        return new { output_path = path, state = reveal ? result.Reveal : result.Play,
            error = reveal ? result.RevealError : result.PlayError };
    }

    private Task<object> ReviewCleanupAsync(JsonElement args, CancellationToken cancellation)
    {
        var (path, id, projectPath) = Completed(args);
        if (!ExportFollowUpActions.OutputAvailable(path))
            throw new InvalidOperationException("El archivo exportado ya no está disponible.");
        if (!controller.IsExportProjectActive(id, projectPath))
            throw new InvalidOperationException("Abre el proyecto de esta exportación para revisar sus descargas.");
        return runtime.ReviewDownloadsAsync(args, cancellation);
    }

    private async Task<object> PreflightAsync(JsonElement args, CancellationToken cancellation)
    {
        var project = ProjectStore.Clone(controller.CurrentProject);
        var sourceProjectPath = controller.ResourceProjectPath;
        var sequence = project.ActiveSequence;
        var options = Options(args, sequence);
        var output = McpJson.String(args, "output_path");
        var recovery = output == null || options.Format != ExportFormat.Mp4 ? null :
            await Task.Run(() => RecoverableExport.Find(output), cancellation);
        if (recovery != null) options = recovery.Options;
        var inspection = recovery == null ? await SequenceExportService.InspectAsync(project, sourceProjectPath, output, options, cancellation) :
            new ExportInspection(recovery.StartSeconds, recovery.EndSeconds, [], []);
        var space = recovery?.Space ?? (output != null && options.Recoverable && inspection.Ready
            ? await Task.Run(() => RecoverableExport.Estimate(output, inspection.EndSeconds - inspection.StartSeconds,
                options.VideoBitrateMbps, options.AudioBitrateKbps), cancellation) : null);
        return new { ready = inspection.Ready && (space?.Fits ?? true), issues = inspection.Issues, warnings = Warnings(inspection),
            recovery = recovery == null ? null : new { directory = recovery.Directory, revision = recovery.Revision,
                completed_frames = recovery.CompletedFrames, total_frames = recovery.TotalFrames },
            required_bytes = space?.RequiredBytes, free_bytes = space?.FreeBytes,
            project_id = project.Id, revision = project.Revision, sequence_id = sequence?.Id,
            start_seconds = inspection.StartSeconds, end_seconds = inspection.EndSeconds,
            width = options.Format == ExportFormat.Wav ? (int?)null : options.Width ?? sequence?.Width,
            height = options.Format == ExportFormat.Wav ? (int?)null : options.Height ?? sequence?.Height, fps = sequence?.Fps.Seconds,
            suggested_name = sequence == null ? null : ExportPresentation.SuggestedName(project, sequence),
            format = options.Format.ToString().ToLowerInvariant(), allow_offline = options.AllowOffline };
    }

    private async Task<object> StartWithNoticeAsync(JsonElement args, bool resume, CancellationToken cancellation)
    {
        var projectId = controller.CurrentProject.Id;
        try { return await PrepareAsync(args, start: true, resume, cancellation); }
        catch (OperationCanceledException) { throw; }
        catch (Exception error)
        {
            if (controller.CurrentProject.Id != projectId) throw;
            if (McpJson.String(args, "output_path") is { Length: > 0 } path && Path.IsPathFullyQualified(path))
                controller.ReportExportFailure(projectId, path, error.Message);
            else controller.ReportNotice("mcp:export:setup", "Error de exportación MCP", error.Message);
            throw;
        }
    }

    private async Task<object> PrepareAsync(JsonElement args, bool start, bool resume, CancellationToken cancellation)
    {
        var project = ProjectStore.Clone(controller.CurrentProject);
        var projectPath = controller.CurrentProjectPath;
        var resourcePath = controller.ResourceProjectPath;
        var path = McpJson.String(args, "output_path") ?? throw new ArgumentException("Falta output_path.");
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("Indica una ruta de salida absoluta.");
        var options = Options(args, project.ActiveSequence);
        if (resume && !SequenceExportService.SupportsRecovery(options.Format))
            throw new InvalidOperationException("La exportación recuperable está disponible para MP4 H.264.");
        var revision = project.Revision;
        if (resume)
            revision = (await Task.Run(() => RecoverableExport.Find(path), cancellation))?.Revision
                ?? throw new InvalidOperationException("No hay una exportación guardada para ese destino.");
        if (args.TryGetProperty("expected_revision", out var expected) &&
            (!expected.TryGetInt32(out var expectedRevision) || revision != expectedRevision))
            throw new InvalidOperationException("La revisión cambió. Consulta de nuevo el montaje.");

        return Describe(await Queue.PrepareAsync(project, resourcePath, projectPath, path,
            options with { Resume = resume }, start, cancellation,
            new ExportFollowUp(McpJson.Bool(args, "open_folder"), McpJson.Bool(args, "play_when_done"),
                McpJson.Bool(args, "review_cleanup"))));
    }

    private object List(JsonElement args)
    {
        var offset = args.TryGetProperty("offset", out var start) && start.TryGetInt32(out var from) ? Math.Max(0, from) : 0;
        var limit = args.TryGetProperty("limit", out var count) && count.TryGetInt32(out var size) ? Math.Clamp(size, 1, 100) : 30;
        return new { available = Queue.AvailabilityError == null, availability_error = Queue.AvailabilityError,
            total = Queue.Jobs.Count, jobs = Queue.Jobs.Skip(offset).Take(limit).Select(Describe).ToArray(),
            inline_jobs = Queue.InlineJobs.Select(DescribeInline).ToArray() };
    }

    private object Remove(JsonElement args)
    {
        Queue.Remove(JobId(args));
        return new { removed = true };
    }

    private object FailureList() => new { total = Queue.Failures.Count,
        failures = Queue.Failures.Take(100).Select(failure => new
        {
            event_id = failure.EventId, job_id = failure.JobId, revision = failure.Revision,
            failed_utc = failure.FailedUtc, error = failure.Error,
            kind = failure.OutputPath == null ? "sequence" : "premiere", output_path = failure.OutputPath
        }).ToArray() };

    private static string JobId(JsonElement args) =>
        McpJson.String(args, "job_id") ?? throw new ArgumentException("Falta job_id.");

    private static GpuExportOptions Options(JsonElement args, Sequence? sequence)
    {
        var mode = McpJson.String(args, "range");
        var hasStart = args.TryGetProperty("start_seconds", out _);
        var hasEnd = args.TryGetProperty("end_seconds", out _);
        if (mode == "custom" && !(hasStart && hasEnd) ||
            (hasStart || hasEnd) && (!(hasStart && hasEnd) || mode is ("all" or "marked")))
            throw new ArgumentException("El rango personalizado requiere start_seconds y end_seconds.");
        var custom = hasStart ? new ExportTimeRange(McpJson.Number(args, "start_seconds"),
            McpJson.Number(args, "end_seconds")) : null;
        var marked = mode switch
        {
            null => sequence?.MarkInSeconds != null && sequence.MarkOutSeconds != null,
            "all" or "custom" => false, "marked" => true,
            _ => throw new ArgumentException("range debe ser all, marked o custom.")
        };
        var format = McpJson.String(args, "format") switch
        {
            null or "mp4" => ExportFormat.Mp4, "wav" => ExportFormat.Wav,
            "hevc" => ExportFormat.Hevc, "prores422" => ExportFormat.ProRes422, "prores4444" => ExportFormat.ProRes4444,
            _ => throw new ArgumentException("format debe ser mp4, hevc, prores422, prores4444 o wav.")
        };
        var encoder = McpJson.String(args, "encoder") switch
        {
            null or "auto" => ExportEncoder.Automatic, "gpu" => ExportEncoder.Gpu, "cpu" => ExportEncoder.Cpu,
            _ => throw new ArgumentException("encoder debe ser auto, gpu o cpu.")
        };
        return new(marked, OptionalInteger("video_bitrate_mbps") ?? 12, OptionalInteger("audio_bitrate_kbps") ?? 192,
            format, encoder, McpJson.Bool(args, "allow_offline"), McpJson.Bool(args, "overwrite"),
            McpJson.Bool(args, "recoverable"), Width: OptionalInteger("width"), Height: OptionalInteger("height"), Range: custom);

        int? OptionalInteger(string key) => !args.TryGetProperty(key, out var value) ? null :
            value.TryGetInt32(out var number) ? number : throw new ArgumentException($"{key} debe ser entero.");
    }

    private static object Warnings(ExportInspection inspection) => inspection.Warnings.Select(warning => new
    {
        clip_id = warning.ClipId, clip_name = warning.ClipName, media_kind = warning.Kind,
        substitution = warning.Substitution, start_seconds = warning.StartSeconds, end_seconds = warning.EndSeconds
    }).ToArray();

    private static object FollowUpState(ExportFollowUp? flags, ExportFollowUpResult? result) => new
    {
        open_folder = flags?.Reveal ?? false, play_when_done = flags?.Play ?? false,
        review_cleanup = flags?.ReviewCleanup ?? false, reveal_state = result?.Reveal,
        play_state = result?.Play, cleanup_state = result?.Cleanup,
        reveal_error = result?.RevealError, play_error = result?.PlayError
    };

    private object Describe(ExportQueueJob job) => new { job_id = job.Id, state = job.State,
        progress = Queue.Progress(job), output_path = job.OutputPath, project_id = job.ProjectId, project_name = job.ProjectName,
        sequence_id = job.SequenceId, sequence_name = job.SequenceName, revision = job.Revision, error = job.Error,
        width = job.Width, height = job.Height, format = job.Options.Format.ToString().ToLowerInvariant(),
        allow_offline = job.Options.AllowOffline, after_export = FollowUpState(job.FollowUp, job.FollowUpResult),
        encoder = job.Encoder?.ToString().ToLowerInvariant(), reused_video_frames = job.ReusedVideoFrames,
        warnings = Warnings(job.Inspection),
        recovery_directory = job.Options.Recoverable && job.State != "completed" ? RecoverableExport.Folder(job.OutputPath) : null,
        start_seconds = job.Inspection.StartSeconds, end_seconds = job.Inspection.EndSeconds,
        created_utc = job.CreatedUtc, finished_utc = job.FinishedUtc };
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Prometheus.Core.Model;

namespace Prometheus.Client.Services;

internal static class H264PrerenderCache
{
    internal sealed record Segment(string Key, int Frames, ExportEncoder Encoder, string Backend,
        string StreamSignature, long Bytes, long LastWriteTicks, string Checksum);

    internal static string Root => Environment.GetEnvironmentVariable("PROMETHEUS_PRERENDER_CACHE_ROOT") ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Prometheus", "Prerender");
    private static string Video(string key) => Path.Combine(Root, key + ".mp4");
    private static string Index(string key) => Path.Combine(Root, key + ".json");

    internal static Segment? Find(PrerenderSpan span)
    {
        if (!span.HasPicture) return null;
        try
        {
            if (!File.Exists(Index(span.Key))) return null;
            var item = JsonSerializer.Deserialize<Segment>(File.ReadAllText(Index(span.Key)));
            if (item == null || item.Key != span.Key || item.Frames != span.Frames) return null;
            var file = new FileInfo(Video(span.Key));
            return file.Exists && file.Length > 0 && file.Length == item.Bytes &&
                file.LastWriteTimeUtc.Ticks == item.LastWriteTicks ? item : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    internal static async Task RenderAsync(Project project, string? projectPath, Sequence output,
        ExportMediaPlan media, IReadOnlyList<PrerenderSpan> spans, IEnumerable<string> heavyKeys,
        GpuExportOptions options, long budget, Action<PrerenderSpan> finished, CancellationToken cancellation)
    {
        if (spans.Count == 0) return;
        Directory.CreateDirectory(Root);
        // Filling the light spans must never evict a prepared heavy span in this montage.
        var active = spans.Select(span => span.Key).Concat(heavyKeys).ToHashSet(StringComparer.Ordinal);
        using var renderer = new GpuExportFrameRenderer(project, projectPath, media, output.Width, output.Height);
        foreach (var span in spans)
        {
            cancellation.ThrowIfCancellationRequested();
            if (Find(span) != null) continue;
            var bytes = (long)Math.Ceiling(span.Frames / output.Fps.Seconds * options.VideoBitrateMbps * 125000 * 1.15);
            MakeRoom(budget, bytes, active);
            var before = PrerenderPlan.Build(project, projectPath, media, output, options, span.Start, span.End);
            if (before.Count != 1 || before[0].Key != span.Key)
                throw new IOException("Un medio cambió antes de procesar el tramo.");
            var temporary = Path.Combine(Root, "work-" + Guid.NewGuid().ToString("N") + ".mp4");
            var metadata = temporary + ".json";
            try
            {
                var encoder = await RenderSpanAsync(renderer, output, options, span, temporary, null, cancellation);
                var signature = await ProbeAsync(temporary, output, span.Frames, cancellation)
                    ?? throw new InvalidDataException("El tramo prerenderizado no pasó la comprobación H.264.");
                var checksum = await ChecksumAsync(temporary, cancellation);
                var after = PrerenderPlan.Build(project, projectPath, media, output, options, span.Start, span.End);
                if (after.Count != 1 || after[0].Key != span.Key)
                    throw new IOException("Un medio cambió mientras se procesaba el tramo.");
                var file = new FileInfo(temporary);
                MakeRoom(budget, file.Length, active);
                var item = new Segment(span.Key, span.Frames, encoder.Mode, encoder.Backend, signature,
                    file.Length, file.LastWriteTimeUtc.Ticks, checksum);
                File.WriteAllText(metadata, JsonSerializer.Serialize(item));
                cancellation.ThrowIfCancellationRequested();
                File.Move(temporary, Video(span.Key), overwrite: true);
                File.Move(metadata, Index(span.Key), overwrite: true);
                finished(span);
            }
            finally
            {
                TryDelete(temporary);
                TryDelete(metadata);
            }
        }
    }

    internal static async Task<ExportResult?> TryExportAsync(Project project, string? projectPath,
        Sequence output, ExportMediaPlan media, ExportInspection inspection, GpuExportOptions options,
        string audio, string destination, IProgress<double>? progress, Action? validateProject,
        CancellationToken cancellation)
    {
        if (options.Format != ExportFormat.Mp4 || !Directory.Exists(Root)) return null;
        var prefix = "export-" + Guid.NewGuid().ToString("N");
        var concat = Path.Combine(Root, prefix + ".ffconcat");
        var temporaries = new List<string>();
        GpuExportFrameRenderer? renderer = null;
        try
        {
            var spans = PrerenderPlan.Build(project, projectPath, media, output, options,
                inspection.StartSeconds, inspection.EndSeconds);
            var candidates = new Dictionary<string, Segment>();
            foreach (var item in spans.Select(Find).OfType<Segment>())
                if (string.Equals(await ChecksumAsync(Video(item.Key), cancellation), item.Checksum, StringComparison.Ordinal))
                    candidates[item.Key] = item;
            var reference = candidates.Values.GroupBy(item => (item.Backend, item.StreamSignature))
                .OrderByDescending(group => group.Sum(item => item.Frames)).FirstOrDefault()?.First();
            if (reference == null) return null;

            var script = new StringBuilder("ffconcat version 1.0\n");
            var frames = spans.Sum(span => span.Frames);
            var reused = 0;
            foreach (var span in spans)
            {
                cancellation.ThrowIfCancellationRequested();
                validateProject?.Invoke();
                string file;
                if (candidates.TryGetValue(span.Key, out var segment) &&
                    segment.Backend == reference.Backend && segment.StreamSignature == reference.StreamSignature)
                {
                    file = Video(span.Key);
                    reused += span.Frames;
                }
                else
                {
                    file = Path.Combine(Root, prefix + "-" + span.FirstFrame.ToString(CultureInfo.InvariantCulture) + ".mp4");
                    temporaries.Add(file);
                    renderer ??= new GpuExportFrameRenderer(project, projectPath, media, output.Width, output.Height);
                    var encoder = await RenderSpanAsync(renderer, output, options, span, file, reference.Backend, cancellation,
                        validateProject);
                    if (encoder.Backend != reference.Backend ||
                        await ProbeAsync(file, output, span.Frames, cancellation) != reference.StreamSignature)
                        return null;
                }
                script.Append("file ").Append(Path.GetFileName(file)).Append('\n');
                script.Append("duration ").Append((span.Frames / output.Fps.Seconds)
                    .ToString("0.#########", CultureInfo.InvariantCulture)).Append('\n');
                progress?.Report(.95 * (span.FirstFrame + span.Frames) / frames);
            }

            File.WriteAllText(concat, script.ToString());
            var duration = inspection.EndSeconds - inspection.StartSeconds;
            await SequenceExportService.RunProcessAsync(SequenceExportService.GpuMuxProcess(concat, audio,
                duration, destination, options.AudioBitrateKbps, concatenate: true),
                "No se pudieron unir los tramos prerenderizados", cancellation);
            await ExportOutputValidation.VerifyAsync(destination, ExportFormat.Mp4, output, duration, frames, cancellation);
            return new(reference.Encoder, inspection.Warnings) { VideoEncoder = reference.Backend, ReusedVideoFrames = reused };
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
                                      JsonException or TimeoutException or InvalidOperationException)
        {
            cancellation.ThrowIfCancellationRequested();
            TryDelete(destination);
            return null;
        }
        finally
        {
            renderer?.Dispose();
            TryDelete(concat);
            foreach (var file in temporaries) TryDelete(file);
        }
    }

    private static Task<(ExportEncoder Mode, string Backend)> RenderSpanAsync(GpuExportFrameRenderer renderer,
        Sequence output, GpuExportOptions options, PrerenderSpan span, string file, string? backend,
        CancellationToken cancellation, Action? validate = null) => SequenceExportService.RenderVideoAsync(renderer, output,
            options.Encoder, options.VideoBitrateMbps * 1_000_000, file, span.Start, 0, span.Frames,
            null, validate, cancellation, independentSegment: true, requiredBackend: backend);

    private static async Task<string?> ProbeAsync(string path, Sequence sequence, int expectedFrames, CancellationToken cancellation)
    {
        var probe = new ProcessStartInfo(LocalMediaService.Tool("ffprobe"));
        foreach (var arg in new[] { "-v", "error", "-read_intervals", "%+#1", "-show_data_hash", "sha256",
            "-show_entries", "stream=codec_type,codec_name,codec_tag_string,profile,level,pix_fmt,width,height,color_range,color_space,color_transfer,color_primaries,sample_aspect_ratio,time_base,avg_frame_rate,nb_frames,extradata_hash:packet=flags",
            "-of", "json", path })
            probe.ArgumentList.Add(arg);
        var run = await ExternalProcess.RunAsync(probe, TimeSpan.FromSeconds(18), cancellation);
        if (run.ExitCode != 0) return null;
        using var data = JsonDocument.Parse(run.Output);
        var root = data.RootElement;
        var video = root.GetProperty("streams").EnumerateArray().ToArray();
        if (video.Length != 1 || Text(video[0], "codec_name") != "h264" ||
            video[0].GetProperty("width").GetInt32() != sequence.Width ||
            video[0].GetProperty("height").GetInt32() != sequence.Height ||
            !int.TryParse(Text(video[0], "nb_frames"), out var number) || number != expectedFrames ||
            !ExportOutputValidation.RateEquals(Text(video[0], "avg_frame_rate"), sequence) ||
            !root.TryGetProperty("packets", out var packets) ||
            !packets.EnumerateArray().Any(packet => Text(packet, "flags")?.StartsWith('K') == true) ||
            Text(video[0], "extradata_hash") == null)
            return null;
        return string.Join("|", video[0].EnumerateObject().Where(property => property.Name != "nb_frames")
            .OrderBy(property => property.Name, StringComparer.Ordinal).Select(property => property.Value.ToString()));

        static string? Text(JsonElement item, string name) =>
            item.TryGetProperty(name, out var field) ? field.GetString() : null;
    }

    private static async Task<string> ChecksumAsync(string path, CancellationToken cancellation)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
        return Convert.ToHexString(await SHA256.HashDataAsync(file, cancellation));
    }

    private static void MakeRoom(long budget, long additional, HashSet<string> protectedKeys)
    {
        var files = new DirectoryInfo(Root).EnumerateFiles("*.mp4")
            .Where(file => file.Name.Length == 68 && file.Name.AsSpan(0, 64).ToString().All(Uri.IsHexDigit))
            .OrderBy(file => file.LastWriteTimeUtc).ToArray();
        var occupancy = files.Sum(file => file.Length);
        var drive = new DriveInfo(Path.GetPathRoot(Root)!);
        if (drive.AvailableFreeSpace < additional + 256L * 1024 * 1024)
            throw new IOException("Disco sin espacio suficiente para el prerender.");
        foreach (var file in files)
        {
            if (occupancy + additional <= budget) return;
            var key = Path.GetFileNameWithoutExtension(file.Name);
            if (protectedKeys.Contains(key)) continue;
            var bytes = file.Length;
            TryDelete(file.FullName);
            if (File.Exists(file.FullName)) continue;
            TryDelete(Index(key));
            occupancy -= bytes;
        }
        if (occupancy + additional > budget)
            throw new IOException("Se alcanzó el límite de disco del prerender.");
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}

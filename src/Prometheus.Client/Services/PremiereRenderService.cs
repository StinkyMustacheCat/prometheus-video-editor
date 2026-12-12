using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Prometheus.Core.Model;
using Prometheus.Core.Primitives;
using Prometheus.Core.Storage;
using Prometheus.Core.Timeline;

namespace Prometheus.Client.Services;

public sealed record PremiereRenderOptions(bool Mgt, bool Transitions);

public static class PremiereRenderService
{
    private readonly record struct Range(Rational Start, Rational End);

    public static Task<IReadOnlyList<string>> PrepareAsync(Project exchange, string? projectPath,
        string xmlPath, PremiereRenderOptions settings, IProgress<string>? progress,
        CancellationToken cancellation)
        => PrepareAsync(exchange, xmlPath, settings, progress, cancellation,
            async (project, path, format, token) =>
            {
                await SequenceExportService.ExportGpuAsync(project, path, projectPath, cancellation: token,
                    options: new GpuExportOptions(true, 20, 192, format, Overwrite: false));
            });

    internal static async Task<IReadOnlyList<string>> PrepareAsync(Project exchange, string xmlPath, PremiereRenderOptions settings, IProgress<string>? progress,
        CancellationToken cancellation, Func<Project, string, ExportFormat, CancellationToken, Task> render)
    {
        var target = exchange.ActiveSequence ?? throw new InvalidOperationException("No hay montaje activo.");
        var original = ProjectStore.Clone(exchange);
        var source = original.ActiveSequence!;
        source.SubtitleAnimation = null;
        var subtitleTracks = source.Tracks.Where(track => track.Role == "subtitle").Select(track => track.Id).ToHashSet();
        source.Clips.RemoveAll(clip => subtitleTracks.Contains(clip.TrackId));
        source.Tracks.RemoveAll(track => subtitleTracks.Contains(track.Id));
        var pictureRanges = settings.Transitions ? Ranges(source, source.VideoTransitions
            .Select(transition => VideoTransitionOperations.Window(source, transition))
            .OfType<VideoTransitionWindow>().Select(window => (window.Start, window.End))) : [];
        var audioRanges = settings.Transitions ? Ranges(source, source.AudioTransitions
            .Select(transition => AudioTransitionOperations.Span(source.Clips, transition))
            .OfType<AudioTransitionSpan>().Select(span => (span.Start, span.End))) : [];
        var assets = exchange.Assets.ToDictionary(asset => asset.Id);
        var tracks = target.Tracks.ToDictionary(track => track.Id);
        var templates = settings.Mgt ? target.Clips.Where(clip => clip.Enabled && tracks[clip.TrackId].Enabled &&
            clip.NestedContent == null && assets.GetValueOrDefault(clip.AssetId)?.Source.Kind == "mgt").ToArray() : [];
        var warnings = new List<string>();
        var total = templates.Length + pictureRanges.Count + audioRanges.Count;
        if (total == 0) return warnings;
        var folder = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(xmlPath))!,
            Path.GetFileNameWithoutExtension(xmlPath) + " - medios");
        if (Directory.Exists(folder) || File.Exists(folder)) folder += "-" + Guid.NewGuid().ToString("N")[..8];
        Directory.CreateDirectory(folder);
        var count = 0;

        async Task<string> Write(Project project, Range range, string name, ExportFormat format)
        {
            cancellation.ThrowIfCancellationRequested();
            var sequence = project.ActiveSequence!;
            sequence.MarkInSeconds = range.Start.Seconds;
            sequence.MarkOutSeconds = range.End.Seconds;
            var path = Path.Combine(folder, $"{++count:000} {name}" + SequenceExportService.Extension(format));
            progress?.Report($"Renderizando {count} de {total} · {name}");
            await render(project, path, format, cancellation);
            cancellation.ThrowIfCancellationRequested();
            return path;
        }

        foreach (var clip in templates)
        {
            var isolated = ProjectStore.Clone(original);
            var isolatedSequence = isolated.ActiveSequence!;
            var child = isolatedSequence.Clips.Single(item => item.Id == clip.Id);
            isolatedSequence.Clips.RemoveAll(item => item.Id != clip.Id);
            isolatedSequence.Tracks.RemoveAll(track => track.Id != clip.TrackId);
            isolatedSequence.VideoTransitions.Clear();
            isolatedSequence.AudioTransitions.Clear();
            var isAudio = tracks[clip.TrackId].Kind == "audio";
            if (!isAudio && clip.Visual.BlendMode != "normal")
                warnings.Add($"«{clip.Name}» requiere revisar su modo de fusión sobre el fondo.");
            var bounds = new Range(clip.TimelineStart, clip.TimelineStart + clip.Duration);
            var path = await Write(isolated, bounds, "MGT", isAudio ? ExportFormat.Wav : ExportFormat.ProRes4444);
            SetMedia(exchange, clip, path, isAudio, clip.Duration);
        }

        if (pictureRanges.Count != 0)
        {
            var picture = ProjectStore.Clone(original);
            var pictureSequence = picture.ActiveSequence!;
            var audioTracks = pictureSequence.Tracks.Where(track => track.Kind == "audio").Select(track => track.Id).ToHashSet();
            pictureSequence.Clips.RemoveAll(clip => audioTracks.Contains(clip.TrackId));
            // The mark range can include a short video gap but must still fit the sequence.
            var lane = CollisionEngine.AddTrack(target, "video");
            lane.Name = "Transiciones renderizadas";
            foreach (var range in pictureRanges)
            {
                var path = await Write(picture, range, "Transición de video", ExportFormat.ProRes422);
                AddMedia(exchange, lane, path, range, audio: false);
            }
            target.VideoTransitions.Clear();
            warnings.Add("Los tramos de transición de video llevan la composición visible en una pista superior.");
        }

        if (audioRanges.Count != 0)
        {
            var lane = CollisionEngine.AddTrack(target, "audio");
            lane.Name = "Fundidos renderizados";
            if (target.Tracks.Any(track => track.Kind == "audio" && track.Enabled && track.Solo)) lane.Solo = true;
            foreach (var range in audioRanges)
            {
                var path = await Write(original, range, "Fundido de audio", ExportFormat.Wav);
                RemoveAudioOverlap(target, range, lane.Id);
                AddMedia(exchange, lane, path, range, audio: true);
            }
            target.AudioTransitions.Clear();
            warnings.Add("Los fundidos renderizados sustituyen la mezcla de audio durante su intervalo.");
        }
        return warnings;
    }

    private static IReadOnlyList<Range> Ranges(Sequence sequence, IEnumerable<(double Start, double End)> spans)
    {
        var result = new List<Range>();
        Rational AtFrame(double time, bool end)
        {
            var frames = Math.Clamp(time, 0, sequence.DurationSeconds) * sequence.Fps.Seconds;
            return new Rational((long)(end ? Math.Ceiling(frames - 1e-7) : Math.Floor(frames + 1e-7)), 1) / sequence.Fps;
        }
        foreach (var span in spans.OrderBy(span => span.Start))
        {
            var range = new Range(AtFrame(span.Start, false), AtFrame(span.End, true));
            if (range.End <= range.Start) continue;
            if (result.Count == 0 || result[^1].End < range.Start) result.Add(range);
            else if (result[^1].End < range.End) result[^1] = result[^1] with { End = range.End };
        }
        return result;
    }

    private static void RemoveAudioOverlap(Sequence sequence, Range render, string renderedTrack)
    {
        var lanes = sequence.Tracks.Where(track => track.Kind == "audio" && track.Id != renderedTrack)
            .Select(track => track.Id).ToHashSet();
        foreach (var clip in sequence.Clips.Where(clip => lanes.Contains(clip.TrackId)).ToArray())
        {
            var start = clip.TimelineStart;
            var end = start + clip.Duration;
            if (end <= render.Start || start >= render.End) continue;
            if (start < render.Start)
            {
                if (end > render.End)
                {
                    var tail = JsonSerializer.Deserialize<Clip>(JsonSerializer.Serialize(clip))!;
                    tail.Id = Guid.NewGuid().ToString("N");
                    TrimStart(tail, render.End, end);
                    sequence.Clips.Add(tail);
                    foreach (var group in sequence.LinkGroups.Where(group => group.ClipIds.Contains(clip.Id)))
                        group.ClipIds.Add(tail.Id);
                }
                clip.Duration = render.Start - start;
            }
            else if (end > render.End) TrimStart(clip, render.End, end);
            else
            {
                sequence.Clips.Remove(clip);
                foreach (var group in sequence.LinkGroups) group.ClipIds.Remove(clip.Id);
            }
        }
        sequence.LinkGroups.RemoveAll(group => group.ClipIds.Count < 2);

        static void TrimStart(Clip clip, Rational start, Rational end)
        {
            clip.SourceIn += (start - clip.TimelineStart) * clip.Speed;
            clip.Duration = end - start;
            clip.TimelineStart = start;
        }
    }

    private static void AddMedia(Project project, Track lane, string path, Range range, bool audio)
    {
        var clip = new Clip { TrackId = lane.Id, Name = Path.GetFileNameWithoutExtension(path),
            TimelineStart = range.Start, Duration = range.End - range.Start };
        SetMedia(project, clip, path, audio, clip.Duration);
        project.ActiveSequence!.Clips.Add(clip);
    }

    private static void SetMedia(Project project, Clip clip, string path, bool audio, Rational duration)
    {
        var sequence = project.ActiveSequence!;
        var stream = new StreamInfo { Id = Guid.NewGuid().ToString("N"), Kind = audio ? "audio" : "video", Ordinal = 0, Duration = duration,
            NominalFps = sequence.Fps, Channels = audio ? 2 : null, SampleRate = audio ? 48000 : null,
            Width = audio ? null : sequence.Width, Height = audio ? null : sequence.Height };
        var asset = new Asset { Id = Guid.NewGuid().ToString("N"), Name = clip.Name, Source = new MediaSource { Kind = "local", Uri = path },
            Streams = [stream], Representations = [new MediaRepresentation { Locator = new Locator(path) }] };
        project.Assets.Add(asset);
        clip.AssetId = asset.Id;
        clip.StreamId = stream.Id;
        clip.SourceIn = Rational.Zero;
        clip.Speed = Rational.One;
        clip.GainDb = 0;
        clip.Balance = 0;
        clip.Visual = new ClipVisualState();
        clip.AudioChannelRouting = null;
        clip.Effects.Clear();
        clip.KeyframeTracks.Clear();
        clip.MgtOverrides.Clear();
    }
}

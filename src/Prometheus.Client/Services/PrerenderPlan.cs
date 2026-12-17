using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using Prometheus.Core.Model;
using Prometheus.Core.Storage;
using Prometheus.Core.Timeline;

namespace Prometheus.Client.Services;

internal sealed record PrerenderSpan(int FirstFrame, int Frames, double Start, double End,
    bool HasPicture, bool Heavy, string Key);

internal static class PrerenderPlan
{
    private const int ChunkSeconds = 8;
    // Preserve cache keys across UI and scheduling releases. Bump this when rendered pixels change.
    private const string RenderVersion = "3.29.0.0";

    internal static bool Supports(ExportFormat format) => format is ExportFormat.Mp4 or ExportFormat.ProRes4444;

    internal static IOrderedEnumerable<PrerenderSpan> Prioritize(IEnumerable<PrerenderSpan> spans) =>
        spans.OrderByDescending(span => span.Heavy).ThenBy(span => span.FirstFrame);
    private sealed record Input(Clip Clip, bool Heavy, string Signature);
    private sealed record Window(VideoTransitionWindow Cut, string Signature);

    internal static IReadOnlyList<PrerenderSpan> Build(Project project, string? projectPath,
        ExportMediaPlan media, Sequence output, GpuExportOptions options, double start, double end)
    {
        var design = project.ActiveSequence!;
        var fps = design.Fps.Seconds;
        if (!Supports(options.Format) || fps <= 0 || end <= start) return [];
        var frames = FrameAt(end);
        if (frames == 0) return [];

        var tracks = design.Tracks.Where(t => t.Enabled && t.Kind == "video").ToDictionary(t => t.Id);
        var roots = design.Clips.Where(c => c.Enabled && c.Speed.Seconds > 0 && tracks.ContainsKey(c.TrackId)).ToArray();
        var cutWindows = design.VideoTransitions.Select(t => VideoTransitionOperations.Window(design, t))
            .OfType<VideoTransitionWindow>().ToArray();
        var cutIds = cutWindows.SelectMany(c => new[] { c.Left.Id, c.Right.Id }).ToHashSet();
        var assetIdentity = new Dictionary<string, string>();
        var assets = project.Assets.ToDictionary(a => a.Id);
        var inputs = roots.Where(c => c.TimelineStart.Seconds < end && c.EndSeconds > start || cutIds.Contains(c.Id))
            .Select(c =>
            {
                var all = Descendants(c).ToArray();
                var track = tracks[c.TrackId];
                var resources = all.SelectMany(item => item.Effects.Concat(
                        item.NestedContent?.Tracks.SelectMany(lane => lane.Effects) ?? []))
                    .Concat(track.Effects).SelectMany(effect => effect.Parameters.Values)
                    .Select(value => value.ResourceId).Where(id => id != null).ToHashSet();
                var resourceFiles = project.EffectResources.Where(r => resources.Contains(r.Id)).Select(r => new
                {
                    r.Id, File = Stamp(r.Relative && projectPath != null
                        ? Path.Combine(ProjectStorage.GetDataDirectory(projectPath), r.Uri) : r.Uri, includePath: false)
                });
                var masks = projectPath == null ? null : all.SelectMany(item => item.SamMaskTracks.Concat(
                        item.MaskLayers.SelectMany(layer => layer.SamMaskTracks)))
                    .Select(t => new { t.Id, File = Stamp(SamMaskTrackStore.PathFor(projectPath, t.Id), includePath: false) });
                var heavy = c.NestedContent != null || NestedRenderTree.HasTrackEffects(track) ||
                    c.Effects.Any(e => e.Enabled && AudioEffects.Find(e.EffectId) == null) ||
                    c.KeyframeTracks.Count > 0 || c.ShapeMask != null || c.SamMasks.Count > 0 ||
                    c.SamMaskTracks.Count > 0 || c.MaskLayers.Any(m => m.Enabled) ||
                    assets.TryGetValue(c.AssetId, out var asset) && (asset.TextOverlay != null || asset.Source.Kind == "mgt");
                return new Input(c, heavy, Fingerprint(new
                {
                    Clip = c, track.Order, track.Role, TrackEffects = track.Effects,
                    Assets = all.Select(item => item.AssetId).Distinct().Select(AssetKey),
                    Resources = resourceFiles, Masks = masks
                }));
            }).ToArray();
        var transitions = cutWindows.Select(c => new Window(c, Fingerprint(c.Transition))).ToArray();
        var subtitles = SubtitleRenderPlan.Enabled(project) ? Fingerprint(new
        {
            design.SubtitleAnimation, design.DurationSeconds, Effects = SubtitleTrack.Find(design)?.Effects,
            Transcript = SubtitleAnimation.BuildTranscript(project)
        }) : null;
        var alpha = options.Format == ExportFormat.ProRes4444;
        var profile = Fingerprint(new
        {
            Schema = 1, Version = RenderVersion,
            Project = project.Id, Montage = design.Id, design.Width, design.Height, design.ColorSpace,
            OutputWidth = output.Width, OutputHeight = output.Height, output.Fps,
            VideoBitrateMbps = alpha ? 0 : options.VideoBitrateMbps,
            Encoder = alpha ? ExportEncoder.Cpu : options.Encoder,
            FFmpeg = Stamp(LocalMediaService.Tool("ffmpeg"), includePath: false),
            Engine = alpha ? "prores_ks" : ProcessingService.Resolve(ProcessingFunction.H264,
                options.Encoder == ExportEncoder.Cpu ? "cpu" : null).Signature
        });
        // Keep the H.264 keys from older versions byte-for-byte compatible.
        if (alpha) profile = Fingerprint(new { profile, options.Format });

        var boundaries = new SortedSet<int> { 0, frames };
        foreach (var input in inputs)
        {
            boundaries.Add(FrameAt(input.Clip.TimelineStart.Seconds));
            boundaries.Add(FrameAt(input.Clip.EndSeconds));
        }
        foreach (var window in transitions)
        {
            boundaries.Add(FrameAt(window.Cut.Start));
            boundaries.Add(FrameAt(window.Cut.End));
        }
        if (design.MarkInSeconds is { } markIn) boundaries.Add(FrameAt(markIn));
        if (design.MarkOutSeconds is { } markOut) boundaries.Add(FrameAt(markOut));
        for (var boundary = Math.Floor(start / ChunkSeconds + 1) * ChunkSeconds; boundary < end; boundary += ChunkSeconds)
            boundaries.Add(FrameAt(boundary));

        var spans = new List<PrerenderSpan>(boundaries.Count - 1);
        var current = 0;
        foreach (var next in boundaries.Skip(1))
        {
            var from = start + current / fps;
            var to = Math.Min(end, start + next / fps);
            var cuts = transitions.Where(window => FrameAt(window.Cut.Start) < next &&
                FrameAt(window.Cut.End) > current).ToArray();
            var visible = inputs.Where(input => FrameAt(input.Clip.TimelineStart.Seconds) < next &&
                FrameAt(input.Clip.EndSeconds) > current || cuts.Any(w =>
                    w.Cut.Left.Id == input.Clip.Id || w.Cut.Right.Id == input.Clip.Id)).ToArray();
            var picture = visible.Length > 0 || subtitles != null;
            var heavy = cuts.Length > 0 || visible.Length > 1 || visible.Any(input => input.Heavy) || subtitles != null;
            var key = picture ? Fingerprint(new
            {
                profile, Frame = Math.Round(start * fps + current, 8), Count = next - current,
                Clips = visible.Select(input => input.Signature), Cuts = cuts.Select(window => window.Signature), subtitles
            }) : "";
            spans.Add(new(current, next - current, from, to, picture, heavy, key));
            current = next;
        }
        return spans;

        int FrameAt(double time) => Math.Max(0, (int)Math.Ceiling((Math.Clamp(time, start, end) - start) * fps - 0.000001));

        string AssetKey(string id)
        {
            if (assetIdentity.TryGetValue(id, out var identity)) return identity;
            if (!assets.TryGetValue(id, out var asset)) return id;
            return assetIdentity[id] = Fingerprint(new
            {
                asset.Id, asset.Source.Kind, asset.SolidColor, asset.TextOverlay, asset.PresentationOrigin,
                asset.Streams, asset.MgtParameters, asset.ContainerFormat,
                Location = TextMediaService.IsGeneratedVisual(asset) ? null : media.VideoSourceIdentity(asset)
            });
        }
    }

    private static IEnumerable<Clip> Descendants(Clip clip)
    {
        yield return clip;
        if (clip.NestedContent == null) yield break;
        foreach (var child in clip.NestedContent.Clips)
            foreach (var item in Descendants(child)) yield return item;
    }

    internal static object? Stamp(string? path, bool includePath = true)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var file = new FileInfo(path);
        return file.Exists ? new { Path = includePath ? file.FullName : null, file.Length, Write = file.LastWriteTimeUtc.Ticks } : null;
    }

    private static string Fingerprint(object data) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(data)));
}

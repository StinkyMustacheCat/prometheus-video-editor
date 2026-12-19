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
    bool HasPicture, bool Heavy, string Key, string? CoveringClipId = null,
    IReadOnlySet<string>? VisibleClipIds = null);

internal static class PrerenderPlan
{
    private const int ChunkSeconds = 8;
    // Preserve cache keys across UI and scheduling releases. Bump this when rendered pixels change.
    private const string RenderVersion = "3.29.0.0";

    internal static bool Supports(ExportFormat format) => format is ExportFormat.Mp4 or ExportFormat.ProRes4444;

    internal static IOrderedEnumerable<PrerenderSpan> Prioritize(IEnumerable<PrerenderSpan> spans) =>
        spans.OrderByDescending(span => span.Heavy).ThenBy(span => span.FirstFrame);
    private sealed record Capsule(string Signature, long LocalFrameOffset);
    private sealed record Input(Clip Clip, bool Heavy, string Signature, Capsule? Reusable, FrameRange[] Picture);
    private readonly record struct FrameRange(int First, int End)
    {
        internal bool Intersects(int first, int end) => First < end && End > first;
    }
    private sealed record Region(int First, int End, Input[] Visible, Window[] Cuts, Capsule? Reusable,
        string? CoveringClipId = null);
    private sealed record Window(VideoTransitionWindow Cut, string Signature);

    internal static IReadOnlyList<PrerenderSpan> Build(Project project, string? projectPath,
        ExportMediaPlan media, Sequence output, GpuExportOptions options, double start, double end)
    {
        var design = project.ActiveSequence!;
        var fps = design.Fps.Seconds;
        if (!Supports(options.Format) || fps <= 0 || end <= start) return [];
        var frames = FrameAt(end);
        if (frames == 0) return [];

        var subtitleScene = SubtitleRenderPlan.Enabled(project);
        var transcript = subtitleScene ? SubtitleAnimation.BuildTranscript(project) : null;
        var tracks = design.Tracks.Where(t => t.Enabled && t.Kind == "video" && (!subtitleScene || t.Role != "subtitle"))
            .ToDictionary(t => t.Id);
        var roots = design.Clips.Where(c => c.Enabled && c.Speed.Seconds > 0 && tracks.ContainsKey(c.TrackId)).ToArray();
        var cutWindows = design.VideoTransitions.Select(t => VideoTransitionOperations.Window(design, t))
            .OfType<VideoTransitionWindow>().ToArray();
        var cutIds = cutWindows.SelectMany(c => new[] { c.Left.Id, c.Right.Id }).ToHashSet();
        var assetIdentity = new Dictionary<string, string>();
        var assets = project.Assets.ToDictionary(a => a.Id);
        var inputs = new List<Input>();
        foreach (var c in roots)
        {
            if ((c.TimelineStart.Seconds >= end || c.EndSeconds <= start) && !cutIds.Contains(c.Id)) continue;
            var picture = MergePicture(PictureWindows(c, 0, 1, start, end, 0)
                .Select(window => new FrameRange(FrameAt(window.Start), FrameAt(window.End))));
            if (picture.Length == 0 && !cutIds.Contains(c.Id)) continue;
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
            var dependencies = new
            {
                Assets = all.Select(item => item.AssetId).Distinct().Select(AssetKey).ToArray(),
                Resources = resourceFiles.ToArray(), Masks = masks?.ToArray()
            };
            var reusable = c.NestedContent is { } content && c.NestedRole == "video" &&
                track.Role != "subtitle" && !NestedRenderTree.HasTrackEffects(track) &&
                StaticContainer(c) && AtFrame(start, out var startFrame) &&
                AtFrame(c.TimelineStart.Seconds, out var position) && AtFrame(c.SourceIn.Seconds, out var local) &&
                !all.Any(item => assets.GetValueOrDefault(item.AssetId)?.Source.Kind == "mgt" ||
                    item.NestedContent?.VideoTransitions.Any(transition => transition.Mgt != null) == true)
                ? new Capsule(Fingerprint(new { c.AssetId, c.Visual, Content = content, dependencies }),
                    startFrame - position + local)
                : null;
            var signature = Fingerprint(new
            {
                Clip = c, track.Order, track.Role, TrackEffects = track.Effects,
                dependencies.Assets, dependencies.Resources, dependencies.Masks
            });
            inputs.Add(new Input(c, heavy, signature, reusable, picture));
        }
        var transitions = cutWindows.Select(c => new Window(c, Fingerprint(c.Transition))).ToArray();
        var subtitles = transcript is { cues.Count: > 0 } ? Fingerprint(new
        {
            design.SubtitleAnimation, design.DurationSeconds, Effects = SubtitleTrack.Find(design)?.Effects, Transcript = transcript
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
        foreach (var window in inputs.SelectMany(input => input.Picture))
        {
            boundaries.Add(window.First);
            boundaries.Add(window.End);
        }
        foreach (var window in transitions)
        {
            boundaries.Add(FrameAt(window.Cut.Start));
            boundaries.Add(FrameAt(window.Cut.End));
        }
        var marks = new HashSet<int>();
        if (design.MarkInSeconds is { } markIn) marks.Add(FrameAt(markIn));
        if (design.MarkOutSeconds is { } markOut) marks.Add(FrameAt(markOut));
        boundaries.UnionWith(marks);

        var regions = new List<Region>();
        var coverage = new Dictionary<string, bool>(StringComparer.Ordinal);
        var current = 0;
        foreach (var next in boundaries.Skip(1))
        {
            var cuts = transitions.Where(window => FrameAt(window.Cut.Start) < next &&
                FrameAt(window.Cut.End) > current).ToArray();
            var visible = inputs.Where(input => input.Picture.Any(window => window.Intersects(current, next)) ||
                cuts.Any(w => w.Cut.Left.Id == input.Clip.Id || w.Cut.Right.Id == input.Clip.Id)).ToArray();
            string? coveringClipId = null;
            if (cuts.Length == 0 && visible.Length > 1)
            {
                var bottom = visible.Min(input => tracks[input.Clip.TrackId].Order);
                var cover = visible.OrderByDescending(input => tracks[input.Clip.TrackId].Order)
                    .FirstOrDefault(input => tracks[input.Clip.TrackId].Order > bottom && CanCover(input.Clip));
                if (cover != null)
                {
                    coveringClipId = cover.Clip.Id;
                    var cutoff = tracks[cover.Clip.TrackId].Order;
                    visible = visible.Where(input => tracks[input.Clip.TrackId].Order >= cutoff).ToArray();
                }
            }
            var reusable = visible.Length == 1 && cuts.Length == 0 && subtitles == null ? visible[0].Reusable : null;
            var previous = regions.LastOrDefault();
            // A razor cut of a portable capsule or a boundary under an opaque layer need not split the result.
            if (previous != null && !marks.Contains(current) && (reusable != null && previous.Reusable == reusable ||
                cuts.Length == 0 && previous.Cuts.Length == 0 &&
                (coveringClipId != null || previous.CoveringClipId != null) && previous.Visible.SequenceEqual(visible)))
                regions[^1] = previous with { End = next, CoveringClipId = coveringClipId ?? previous.CoveringClipId };
            else
                regions.Add(new(current, next, visible, cuts, reusable, coveringClipId));
            current = next;
        }

        var spans = new List<PrerenderSpan>(regions.Count);
        var timelineChunks = new SortedSet<int>();
        for (var boundary = Math.Floor(start / ChunkSeconds + 1) * ChunkSeconds; boundary < end; boundary += ChunkSeconds)
            timelineChunks.Add(FrameAt(boundary));
        foreach (var region in regions)
        {
            var first = region.First;
            var visibleIds = region.CoveringClipId == null ? null : region.Visible.SelectMany(input => Descendants(input.Clip))
                .Select(clip => clip.Id).ToHashSet(StringComparer.Ordinal);
            if (region.Reusable is { } capsule)
            {
                var chunkFrames = Math.Max(1, (int)Math.Round(fps * ChunkSeconds));
                var local = capsule.LocalFrameOffset + first;
                for (var seam = (long)Math.Floor((double)local / chunkFrames) * chunkFrames + chunkFrames;
                    seam < capsule.LocalFrameOffset + region.End; seam += chunkFrames)
                    Emit((int)(seam - capsule.LocalFrameOffset));
            }
            else
            {
                foreach (var seam in timelineChunks.GetViewBetween(region.First + 1, region.End))
                    if (seam < region.End) Emit(seam);
            }
            Emit(region.End);

            void Emit(int next)
            {
                var picture = region.Visible.Length > 0 || subtitles != null;
                var heavy = region.Cuts.Length > 0 || region.Visible.Length > 1 ||
                    region.Visible.Any(input => input.Heavy) || subtitles != null;
                var key = region.Reusable is { } reusable
                    ? Fingerprint(new { profile, Capsule = reusable.Signature, LocalFrame = reusable.LocalFrameOffset + first, Count = next - first })
                    : !picture ? "" : Fingerprint(new
                    {
                        profile, Frame = Math.Round(start * fps + first, 8), Count = next - first,
                        Clips = region.Visible.Select(input => input.Signature),
                        Cuts = region.Cuts.Select(window => window.Signature), subtitles
                    });
                spans.Add(new(first, next - first, start + first / fps, Math.Min(end, start + next / fps),
                    picture, heavy, key, region.CoveringClipId, visibleIds));
                first = next;
            }
        }
        return spans;

        bool CanCover(Clip clip)
        {
            if (!coverage.TryGetValue(clip.Id, out var result))
                coverage[clip.Id] = result = PrerenderOcclusion.CanCover(clip, tracks[clip.TrackId],
                    assets.GetValueOrDefault(clip.AssetId), media, output);
            return result;
        }

        bool AtFrame(double time, out long frame)
        {
            var exact = time * fps;
            frame = (long)Math.Round(exact);
            return Math.Abs(exact - frame) < 0.000001;
        }

        IEnumerable<(double Start, double End)> PictureWindows(Clip clip, double bias, double rate,
            double lower, double upper, int depth)
        {
            lower = Math.Max(lower, (clip.TimelineStart.Seconds - bias) / rate);
            upper = Math.Min(upper, (clip.EndSeconds - bias) / rate);
            if (upper <= lower) yield break;
            if (clip.NestedContent == null || depth >= 16)
            {
                yield return (lower, upper);
                yield break;
            }
            if (clip.NestedRole != "video") yield break;

            var content = clip.NestedContent;
            var childBias = clip.SourceIn.Seconds + (bias - clip.TimelineStart.Seconds) * clip.Speed.Seconds;
            var childRate = rate * clip.Speed.Seconds;
            if (content.VideoTransitions.Count > 0)
            {
                var scope = VideoTransitionOperations.NestedSequence(content, design.Fps);
                foreach (var window in content.VideoTransitions.Select(t => VideoTransitionOperations.Window(scope, t))
                    .OfType<VideoTransitionWindow>())
                {
                    var from = Math.Max(lower, (window.Start - childBias) / childRate);
                    var to = Math.Min(upper, (window.End - childBias) / childRate);
                    if (to > from) yield return (from, to);
                }
            }
            var trackIds = content.Tracks.Where(track => track.Enabled && track.Kind == "video").Select(track => track.Id).ToHashSet();
            foreach (var child in content.Clips.Where(child => child.Enabled && child.Speed.Seconds > 0 && trackIds.Contains(child.TrackId)))
                foreach (var window in PictureWindows(child, childBias, childRate, lower, upper, depth + 1))
                    yield return window;
        }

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

    private static bool StaticContainer(Clip clip) =>
        clip.Speed.Seconds == 1 && ClipBlendModes.GpuId(clip.Visual.BlendMode) == 0 &&
        clip.KeyframeTracks.Count == 0 && clip.Effects.All(effect => !effect.Enabled) &&
        clip.ShapeMask == null && clip.SamMasks.Count == 0 && clip.SamMaskTracks.Count == 0 &&
        clip.MaskLayers.All(mask => !mask.Enabled);

    private static FrameRange[] MergePicture(IEnumerable<FrameRange> windows)
    {
        var result = new List<FrameRange>();
        foreach (var window in windows.Where(window => window.First < window.End).OrderBy(window => window.First))
        {
            if (result.Count == 0 || result[^1].End < window.First) result.Add(window);
            else if (result[^1].End < window.End) result[^1] = result[^1] with { End = window.End };
        }
        return result.ToArray();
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

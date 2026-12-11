using System;
using System.Collections.Generic;
using System.Linq;
using Prometheus.Core.Model;
using Prometheus.Core.Primitives;

namespace Prometheus.Core.Timeline;

public sealed record NestedRenderLayer(Clip Clip, Track Track, double SourceSeconds, double LocalTimelineSeconds,
    IReadOnlyList<Clip> Containers, IReadOnlyList<double> ContainerTimelineSeconds, IReadOnlyList<int> OrderPath,
    VideoTransitionFrame? Transition = null)
{
    public IReadOnlyList<(int Depth, VideoTransitionFrame Frame)> NestedTransitions { get; init; } = [];
}

public static class NestedRenderPlan
{
    public static IReadOnlyList<double> UpcomingStarts(Project project, double from, double to, string kind) =>
        UpcomingStarts(project, from, to, kind, true);

    public static IReadOnlyList<double> UpcomingStarts(Project project, double from, double to, string kind, bool includeSubtitles)
    {
        var sequence = project.ActiveSequence;
        if (sequence == null || to <= from) return Array.Empty<double>();
        var starts = new List<double>();
        VisitStarts(sequence.Tracks, sequence.Clips, kind, from, to, 0, 1,
            double.NegativeInfinity, double.PositiveInfinity, starts, 0, includeSubtitles, sequence.Fps, sequence);
        return starts.Distinct().OrderBy(value => value).ToArray();
    }

    private static void VisitStarts(IReadOnlyList<Track> tracks, IReadOnlyList<Clip> clips,
        string kind, double from, double to, double bias, double rate,
        double visibleStart, double visibleEnd, List<double> starts, int depth, bool includeSubtitles, Rational fps,
        Sequence? transitionScope)
    {
        if (depth >= 16) return;
        if (kind == "video" && transitionScope != null)
            foreach (var transition in transitionScope.VideoTransitions)
                if (VideoTransitionOperations.Window(transitionScope, transition) is { } window)
                {
                    var start = Math.Max(visibleStart, (window.Start - bias) / rate);
                    var end = Math.Min(visibleEnd, (window.End - bias) / rate);
                    if (start > from && start <= to && start < end) starts.Add(start);
                }
        foreach (var track in tracks.Where(t => t.Kind == kind && t.Enabled && (includeSubtitles || depth > 0 || t.Role != "subtitle")))
        foreach (var clip in clips.Where(c => c.TrackId == track.Id && c.Enabled && c.Speed.Seconds > 0))
        {
            var start = (clip.TimelineStart.Seconds - bias) / rate;
            var end = (clip.EndSeconds - bias) / rate;
            var clippedStart = Math.Max(start, visibleStart);
            var clippedEnd = Math.Min(end, visibleEnd);
            if (clippedEnd <= from || clippedStart > to || clippedStart >= clippedEnd) continue;
            if (clippedStart > from && clippedStart <= to) starts.Add(clippedStart);
            if (clip.NestedContent == null || clip.NestedRole != kind) continue;
            var speed = clip.Speed.Seconds;
            var nextBias = clip.SourceIn.Seconds + (bias - clip.TimelineStart.Seconds) * speed;
            var content = clip.NestedContent;
            VisitStarts(content.Tracks, content.Clips, kind, from, to,
                nextBias, rate * speed, clippedStart, clippedEnd, starts, depth + 1, includeSubtitles, fps,
                kind == "video" && content.VideoTransitions.Count > 0 ? VideoTransitionOperations.NestedSequence(content, fps) : null);
        }
    }

    public static IReadOnlyList<NestedRenderLayer> At(Project project, double time, string kind) => At(project, time, kind, true);

    public static IReadOnlyList<NestedRenderLayer> At(Project project, double time, string kind, bool includeSubtitles)
    {
        var sequence = project.ActiveSequence;
        if (sequence == null) return Array.Empty<NestedRenderLayer>();
        var result = new List<NestedRenderLayer>();
        VisitLevel(project, sequence.Tracks, sequence.Clips, time, kind, [], [], [], result, 0,
            sequence.Fps, sequence, includeSubtitles);
        return result.OrderBy(x => string.Join("/", x.OrderPath.Select(n => n.ToString("D8")))).ToList();
    }

    private static void VisitLevel(Project project, IReadOnlyList<Track> tracks, IReadOnlyList<Clip> clips,
        double time, string kind, List<Clip> ancestors, List<double> ancestorTimes, List<int> order,
        List<NestedRenderLayer> result, int depth, Rational fps, Sequence? transitionScope, bool includeSubtitles)
    {
        var transitions = kind == "video" && transitionScope is { VideoTransitions.Count: > 0 }
            ? VideoTransitionOperations.FramesAt(transitionScope, time).ToLookup(frame => frame.Window.Left.TrackId)
            : null;
        foreach (var track in tracks.Where(t => t.Kind == kind && t.Enabled && (includeSubtitles || t.Role != "subtitle")).OrderBy(t => t.Order))
        {
            var frame = transitions?[track.Id].FirstOrDefault();
            foreach (var clip in clips.Where(c => c.TrackId == track.Id && c.Enabled))
            {
                var involved = frame != null && (clip.Id == frame.Window.Left.Id || clip.Id == frame.Window.Right.Id);
                if (involved)
                {
                    var useLeft = frame!.Time < frame.Window.Cut - 1e-7;
                    if (frame.Window.Transition.Kind != VideoTransitionOperations.Dissolve && frame.Window.Transition.Mgt == null &&
                        (clip.Id == frame.Window.Left.Id) != useLeft) continue;
                }
                else if (clip.TimelineStart.Seconds > time || time >= clip.EndSeconds) continue;

                var first = result.Count;
                Visit(project, clip, track, involved ? VideoTransitionOperations.SampleTime(project, frame!, clip) : time,
                    kind, ancestors, ancestorTimes,
                    [.. order, depth == 0 && track.Role == "subtitle" ? int.MaxValue / 2 : track.Order], result, depth, fps);
                if (involved)
                    for (var i = first; i < result.Count; i++)
                        result[i] = depth == 0 ? result[i] with { Transition = frame } :
                            result[i] with { NestedTransitions = [.. result[i].NestedTransitions, (depth, frame!)] };
            }
        }
    }


    public static IReadOnlyList<NestedRenderLayer> TransitionFallback(Project project, VideoTransitionFrame frame, Clip clip)
    {
        var layers = new List<NestedRenderLayer>();
        var lastVisible = Math.Max(clip.TimelineStart.Seconds, clip.EndSeconds - 1 / frame.Window.Fps);
        var time = Math.Clamp(frame.Time, clip.TimelineStart.Seconds, lastVisible);
        var sequence = project.ActiveSequence!;
        var track = sequence.Tracks.First(item => item.Id == clip.TrackId);
        Visit(project, clip, track, time, "video", [], [], [track.Order], layers, 0, sequence.Fps);
        return layers;
    }

    private static void Visit(Project project, Clip clip, Track track, double time, string kind,
        List<Clip> ancestors, List<double> ancestorTimes, List<int> order,
        List<NestedRenderLayer> result, int depth, Rational fps)
    {
        if (depth >= 16) throw new InvalidOperationException("Demasiados niveles de medios anidados.");
        var sourceTime = clip.SourceIn.Seconds + (time - clip.TimelineStart.Seconds) * clip.Speed.Seconds;
        if (clip.NestedContent == null)
        {
            result.Add(new NestedRenderLayer(clip, track, sourceTime, time, ancestors.ToArray(),
                ancestorTimes.ToArray(), order.ToArray()));
            return;
        }
        if (clip.NestedRole != kind) return;
        var nextAncestors = new List<Clip>(ancestors) { clip };
        var nextTimes = new List<double>(ancestorTimes) { time };
        var content = clip.NestedContent;
        VisitLevel(project, content.Tracks, content.Clips, sourceTime, kind, nextAncestors, nextTimes, order, result,
            depth + 1, fps, kind == "video" && content.VideoTransitions.Count > 0
                ? VideoTransitionOperations.NestedSequence(content, fps) : null, includeSubtitles: true);
    }
}

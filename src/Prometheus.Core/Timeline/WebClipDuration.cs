using System;
using System.Linq;
using Prometheus.Core.Model;
using Prometheus.Core.Primitives;

namespace Prometheus.Core.Timeline;

public static class WebClipDuration
{
    public static void Apply(Project project, string assetId, double sourceDuration, bool completed)
    {
        if (!double.IsFinite(sourceDuration) || sourceDuration <= 0) return;
        foreach (var sequence in project.Sequences)
        {
            foreach (var clip in sequence.Clips.Where(c => c.AssetId == assetId && c.WebAutoDurationSeconds.HasValue))
            {
                var edited = Math.Abs(clip.Duration.Seconds - clip.WebAutoDurationSeconds!.Value) > 1.0 / 48000 ||
                    Math.Abs(clip.Speed.Seconds - 1) > 1.0 / 48000;
                // Metadata can arrive while the editor is trimming. Keep the reservation
                // marker until the real stream is attached, even for manually edited clips.
                if (edited && !completed) continue;
                var next = sequence.Clips.Where(c => c.TrackId == clip.TrackId && c.Id != clip.Id && c.TimelineStart.Seconds >= clip.TimelineStart.Seconds)
                    .OrderBy(c => c.TimelineStart.Seconds).FirstOrDefault();
                var stream = completed ? project.Assets.FirstOrDefault(a => a.Id == assetId)?.Streams
                    .FirstOrDefault(s => s.Id == clip.StreamId) : null;
                var sourceEnd = stream is { Kind: not "image", Duration.Seconds: > 0 }
                    ? Math.Min(sourceDuration, stream.Duration.Seconds) : sourceDuration;
                if (!edited && clip.WebRequestedOutSeconds is > 0)
                    sourceEnd = Math.Min(sourceEnd, clip.WebRequestedOutSeconds.Value);
                var available = Math.Max(0, sourceEnd - clip.SourceIn.Seconds) / Math.Max(0.001, clip.Speed.Seconds);
                if (next != null) available = Math.Min(available, next.TimelineStart.Seconds - clip.TimelineStart.Seconds);
                var duration = Math.Max(1.0 / Math.Max(1, sequence.Fps.Seconds),
                    edited ? Math.Min(clip.Duration.Seconds, available) : available);
                clip.Duration = Rational.Time(duration);
                clip.WebAutoDurationSeconds = completed ? null : duration;
                if (completed) clip.WebRequestedOutSeconds = null;
            }
        }
    }
}

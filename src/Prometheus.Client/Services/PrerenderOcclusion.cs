using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Text.Json;
using Prometheus.Core.Model;
using Prometheus.Core.Timeline;

namespace Prometheus.Client.Services;

/// <summary>Proves that a top-level image completely replaces the pixels below it.</summary>
internal static class PrerenderOcclusion
{
    private readonly record struct Source(string Path, long Length, long LastWriteTicks);
    private static readonly ConcurrentDictionary<Source, (int Width, int Height)> Sizes = new();

    internal static bool CanCover(Clip clip, Track track, Asset? asset, ExportMediaPlan media, Sequence output)
    {
        if (asset == null || !IsPlain(clip, track) || asset.TextOverlay != null || asset.Source.Kind == "mgt")
            return false;
        if (asset.SolidColor != null)
            return CoversCanvas(clip, output.Width, output.Height, output.Width, output.Height);

        // The export renderer reads the first video stream. Skip files with alternative video streams.
        var streams = asset.Streams.Where(stream => stream.Kind == "video").ToArray();
        if (streams.Length != 1 || streams[0].Id != clip.StreamId || streams[0].Codec != "h264" ||
            media.UsesProxy(asset) || media.VideoPath(asset) is not { } path)
            return false;

        try
        {
            var file = new FileInfo(path);
            if (!file.Exists) return false;
            if (Sizes.Count >= 256) Sizes.Clear();
            var size = Sizes.GetOrAdd(new Source(file.FullName, file.Length, file.LastWriteTimeUtc.Ticks),
                source => GpuVideoSurface.ProbeOpaqueFrameSize(source.Path));
            return CoversCanvas(clip, output.Width, output.Height, size.Width, size.Height);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            InvalidOperationException or TimeoutException or JsonException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    internal static bool IsPlain(Clip clip, Track track) =>
        track.Role != "subtitle" && !NestedRenderTree.HasTrackEffects(track) && clip.NestedContent == null &&
        clip.Visual.Opacity == 1 && clip.Visual.RotationDegrees == 0 && ClipBlendModes.GpuId(clip.Visual.BlendMode) == 0 &&
        clip.KeyframeTracks.Count == 0 && clip.Effects.All(effect => !effect.Enabled) &&
        clip.ShapeMask == null && clip.SamMasks.Count == 0 && clip.SamMaskTracks.Count == 0 &&
        clip.MaskLayers.All(mask => !mask.Enabled);

    internal static bool CoversCanvas(Clip clip, int width, int height, int sourceWidth, int sourceHeight)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0) return false;
        var rect = PreviewGeometry.PlaceLayer(width, height, sourceWidth, sourceHeight, clip.Visual);
        return rect.X <= 0 && rect.Y <= 0 && rect.X + rect.Width >= width && rect.Y + rect.Height >= height;
    }
}


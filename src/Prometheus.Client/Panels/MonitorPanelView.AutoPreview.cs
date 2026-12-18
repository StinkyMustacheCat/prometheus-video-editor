using System;
using System.Collections.Generic;
using Avalonia.Controls;
using Prometheus.Client.Services;
using Prometheus.Core.Model;
using Prometheus.Core.Timeline;

namespace Prometheus.Client.Panels;

public partial class MonitorPanelView
{
    private readonly Dictionary<(string ClipId, string Path), AutoPreviewReaderBudget> _autoReaders = new();
    private readonly Dictionary<string, DateTime> _rejectedPreviewProxies = new(StringComparer.OrdinalIgnoreCase);
    private readonly bool _experimentalSoftwarePlayback = Environment.GetEnvironmentVariable("PROMETHEUS_O1_SOFTWARE_PLAYBACK") == "1";
    private readonly bool _experimentalSoftwareFallbackScale = Environment.GetEnvironmentVariable("PROMETHEUS_O1_SOFTWARE_FALLBACK_SCALE") == "1";

    private string? FindPreviewProxy(Project project, NestedRenderLayer layer, string path)
    {
        if (!UsesAutoPreview || _transport?.IsPlaying != true || !AlphaPreviewProxy.IsCandidate(path)) return null;
        var original = AlphaPreviewProxy.Original(SubtitleRenderPlan.Asset(project, layer.Clip));
        if (!string.Equals(path, original, StringComparison.OrdinalIgnoreCase) ||
            AlphaPreviewProxy.Find(path) is not { } proxy) return null;
        return _rejectedPreviewProxies.TryGetValue(proxy, out var rejected) &&
            rejected == System.IO.File.GetLastWriteTimeUtc(proxy) ? null : proxy;
    }

    private void RejectPreviewProxy(string path)
    {
        _rejectedPreviewProxies[path] = System.IO.File.GetLastWriteTimeUtc(path);
        _transport?.Diagnostics.Current?.Count("alpha_proxy_fallback");
    }

    private int SourcePreviewEdge(Project project, NestedRenderLayer layer, string path)
    {
        if (_transport?.IsPlaying != true) return PreviewLongEdge;
        var highReduced = PreviewUserSettings.QualityIndex == PreviewUserSettings.HighQualityIndex && _previewLoad.Reduce;
        // Automatic preview can reduce transport of opaque software-decoded video
        // frames after this source has been found to need the software path. Pause,
        // exact capture and export retain their original reader size.
        var allowSoftwareFallbackScale = UsesAutoPreview || (_experimentalSoftwareFallbackScale &&
            (UsesDynamicPreview || PreviewUserSettings.QualityIndex == PreviewUserSettings.HighQualityIndex));
        if (allowSoftwareFallbackScale && _experimentalSoftwarePlayback && (_opaqueSoftwareFallbacks.ContainsKey(
                (path, System.IO.File.GetLastWriteTimeUtc(path), UsesFrameLockedPreview(project, layer))) ||
            _nestedLayers.Exists(entry => string.Equals(entry.Path, path, StringComparison.OrdinalIgnoreCase) &&
                entry.Gpu?.UsesOpaqueSoftwareReader == true)))
        {
            if (UsesAutoPreview) return VisiblePreviewEdge();
            var fallbackAsset = SubtitleRenderPlan.Asset(project, layer.Clip);
            var streamInfo = fallbackAsset?.Streams.Find(item =>
                item.Kind == "video" && item.Id == layer.Clip.StreamId);
            streamInfo ??= fallbackAsset?.Streams.Find(item => item.Kind == "video");
            var fps = streamInfo?.NominalFps.Seconds ?? 0;
            if ((double)(streamInfo?.Width ?? 0) * (streamInfo?.Height ?? 0) * (fps > 0 ? fps : 30) > 150_000_000)
                return VisiblePreviewEdge();
        }
        if (!UsesAutoPreview && !highReduced) return PreviewLongEdge;
        var key = (layer.Clip.Id, path);
        if (UsesAutoPreview && _autoReaders.TryGetValue(key, out var measured)) return measured.Edge;

        var asset = SubtitleRenderPlan.Asset(project, layer.Clip);
        var stream = asset?.Streams.Find(item => item.Kind == "video" && item.Id == layer.Clip.StreamId)
            ?? asset?.Streams.Find(item => item.Kind == "video");
        // Alta can already reduce the compositor under sustained load. Keep some
        // headroom for transformations without transferring the full-size frame.
        return AutoPreviewReaderBudget.InitialEdge(path, stream, highReduced ? 1280 : VisiblePreviewEdge());
    }

    private int VisiblePreviewEdge(int minimum = DynamicPreviewBudget.AutomaticMinimumEdge)
    {
        var width = Math.Min(NestedLayerHost.Bounds.Width, ViewportHost.Bounds.Width);
        var height = Math.Min(NestedLayerHost.Bounds.Height, ViewportHost.Bounds.Height);
        var scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        return Math.Max(minimum, (int)(Math.Ceiling(Math.Max(width, height) * scaling / 64) * 64));
    }

    private void ResetReaderEvidence()
    {
        foreach (var budget in _autoReaders.Values) budget.ResetEvidence();
    }

    private void ObservePreviewReader(NestedLayer entry, GpuVideoSurface surface, TimeSpan work,
        double sequenceFps, double playbackRate, PlaybackDiagnostics.Run? measurement)
    {
        if (!UsesAutoPreview || _transport?.IsPlaying != true || !surface.HasReusableMovAlpha) return;
        measurement?.RecordReaderSize(surface.Width, surface.Height);
        var key = (entry.ClipId, entry.Path);
        if (!_autoReaders.TryGetValue(key, out var budget))
            _autoReaders.Add(key, budget = new AutoPreviewReaderBudget(entry.PreviewEdge));
        if (budget.Edge != entry.PreviewEdge) return;
        var fps = Math.Min(Math.Min(PreviewFps, sequenceFps),
            (surface.SourceFrameRate ?? sequenceFps) * playbackRate);
        budget.Observe(_previewClock.Elapsed, work, fps, surface.MovAlphaSourceLongEdge);
        if (budget.Edge != entry.PreviewEdge)
            measurement?.Count(budget.Edge != 0 && (entry.PreviewEdge == 0 || budget.Edge < entry.PreviewEdge)
                ? "reader_lowered" : "reader_raised");
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Rendering.Composition;
using Prometheus.Client.Services;
using Prometheus.Core.Model;
using Prometheus.Core.Timeline;

namespace Prometheus.Client.Panels;

public partial class MonitorPanelView
{
    private sealed class GroupLayer : IDisposable
    {
        public required Border Host { get; init; }
        public required CompositionDrawingSurface Drawing { get; init; }
        public required Compositor Compositor { get; init; }
        public required CompositionSurfaceVisual Visual { get; init; }
        public required GpuGroupSurface Gpu { get; init; }

        public void Fit(double width, double height)
        {
            Visual.Size = new(width, height);
            Visual.Offset = new Vector3D(0, 0, 0);
            Visual.CenterPoint = new Vector3D(width / 2, height / 2, 0);
            Visual.Scale = new Vector3D(1, -1, 1);
        }

        public void Dispose() => Release(keepDrawing: false);

        public void Release(bool keepDrawing)
        {
            ElementComposition.SetElementChildVisual(Host, null);
            if (keepDrawing) Visual.Surface = null;
            Gpu.Dispose();
            if (!keepDrawing) Drawing.Dispose();
        }
    }

    private readonly bool _reuseDrawingSurfaces = Environment.GetEnvironmentVariable("PROMETHEUS_O3_REUSE_DRAWING_SURFACES") == "1";
    private readonly List<(Compositor Compositor, CompositionDrawingSurface Drawing, long Bytes)> _idleDrawings = new();
    private long DrawingCacheBytes => _idleDrawings.Sum(item => item.Bytes);

    private CompositionDrawingSurface TakeDrawingSurface(Compositor compositor)
    {
        // A drawing belongs to its compositor. Retire entries on a context change.
        for (var index = _idleDrawings.Count - 1; index >= 0; index--)
        {
            var item = _idleDrawings[index];
            if (!ReferenceEquals(item.Compositor, compositor))
            {
                item.Drawing.Dispose();
                _idleDrawings.RemoveAt(index);
                MemoryDiagnostics.DrawingRemoved(item.Bytes);
            }
        }
        if (_idleDrawings.Count == 0) return compositor.CreateDrawingSurface();
        var cached = _idleDrawings[^1];
        _idleDrawings.RemoveAt(_idleDrawings.Count - 1);
        MemoryDiagnostics.DrawingRemoved(cached.Bytes);
        _transport?.Diagnostics.Current?.Count("composition_drawing_reused");
        return cached.Drawing;
    }

    private bool ReleaseIdleDrawing()
    {
        if (_idleDrawings.Count == 0) return false;
        var cached = _idleDrawings[0];
        _idleDrawings.RemoveAt(0);
        MemoryDiagnostics.DrawingRemoved(cached.Bytes);
        cached.Drawing.Dispose();
        return true;
    }

    private GroupLayer? _groupLayer;
    private readonly PreviewLoadBudget _previewLoad = new();
    private readonly DynamicPreviewBudget _dynamicPreview = new();
    private (int Width, int Height, bool Auto) _lastReportedResolution;
    private TimeSpan _lastGroupUpdate;
    private bool _lastGroupReplaced;
    private readonly bool _experimentalReaderPolling = Environment.GetEnvironmentVariable("PROMETHEUS_O1_POLL_DURING_PRESENTATION") == "1";

    private int AdaptiveMinimumEdge => UsesAutoPreview
        ? DynamicPreviewBudget.AutomaticMinimumEdge : DynamicPreviewBudget.DynamicMinimumEdge;

    private void ResetDynamicPreview()
    {
        _pendingRender?.Cancel();
        _previewRevision++;
        _dynamicPreview.Reset();
    }

    private void ObserveDynamicPreview(double time, TimeSpan renderElapsed, Sequence sequence)
    {
        var previous = _dynamicPreview.Level;
        if (_groupLayer == null) return;
        // In Auto, use only time spent submitting and presenting the group. A slow
        // reader or CEF scene should not also shrink the compositor.
        var elapsed = UsesAutoPreview ? _lastGroupUpdate : renderElapsed;
        var work = UsesAutoPreview ? _lastGroupUpdate : _groupLayer.Gpu.LastCompositionWork;
        var minimum = AdaptiveMinimumEdge;
        var baseline = Math.Min(Math.Max(sequence.Width, sequence.Height), VisiblePreviewEdge(minimum));
        var maximumLevel = DynamicPreviewBudget.MaximumLevel(baseline, minimum);
        var timelineFrame = (long)Math.Floor(time * sequence.Fps.Seconds + 0.00001);
        _dynamicPreview.ObserveFrame(timelineFrame, _lastGroupReplaced, _previewClock.Elapsed,
            elapsed, work, Math.Min(PreviewFps, sequence.Fps.Seconds), maximumLevel);
        if (previous != _dynamicPreview.Level)
            _transport?.Diagnostics.Current?.Count(previous < _dynamicPreview.Level ? "dynamic_lowered" : "dynamic_raised");
    }

    private void UpdateDynamicResolutionLabel()
    {
        if ((!UsesDynamicPreview && !UsesAutoPreview) || _groupLayer == null)
        {
            DynamicResolutionLabel.IsVisible = false;
            return;
        }
        var size = (_groupLayer.Gpu.Width, _groupLayer.Gpu.Height, UsesAutoPreview);
        if (size != _lastReportedResolution)
        {
            _lastReportedResolution = size;
            var mode = UsesAutoPreview ? "Automática" : "Dinámica";
            DynamicResolutionLabel.Text = $"{mode} · {size.Width}×{size.Height}";
        }
        DynamicResolutionLabel.IsVisible = true;
    }

    private async Task RenderGroupAsync(Project project, IReadOnlyList<NestedRenderLayer> layers,
        CancellationToken cancellation = default)
    {
        var sequence = project.ActiveSequence ?? throw new InvalidOperationException("No hay montaje activo.");
        var longEdge = Math.Max(sequence.Width, sequence.Height);
        var edge = PreviewLongEdge;
        if ((UsesDynamicPreview || UsesAutoPreview) && _transport?.IsPlaying == true)
        {
            var minimum = AdaptiveMinimumEdge;
            // Downscale the presentation surface only. The montage and its readers keep their own sizes.
            edge = _dynamicPreview.PlaybackEdge(longEdge, VisiblePreviewEdge(minimum), minimum);
        }
        else if (PreviewUserSettings.QualityIndex == PreviewUserSettings.HighQualityIndex &&
                 _previewLoad.Reduce && _transport?.IsPlaying == true && layers.Count >= 3)
        {
            var rasterScale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
            var screenEdge = Math.Max(NestedLayerHost.Bounds.Width, NestedLayerHost.Bounds.Height) * rasterScale;
            edge = (int)Math.Clamp(Math.Ceiling(screenEdge / 64) * 64, 640, 1280);
        }
        var scale = edge > 0 && edge < longEdge ? (double)edge / longEdge : 1;
        var width = Math.Max(1, (int)Math.Round(sequence.Width * scale));
        var height = Math.Max(1, (int)Math.Round(sequence.Height * scale));
        var previous = _groupLayer;
        var replacement = previous == null || previous.Gpu.PresentationFailed ||
            previous.Gpu.Width != width || previous.Gpu.Height != height;
        var group = previous;
        if (replacement)
        {
            var host = new Border { Background = Brushes.Transparent, IsHitTestVisible = false, ZIndex = 1000 };
            NestedLayerHost.Children.Add(host);
            GpuGroupSurface? gpu = null;
            CompositionDrawingSurface? drawing = null;
            try
            {
                var element = ElementComposition.GetElementVisual(host);
                for (var attempt = 0; element == null && attempt < 20; attempt++)
                {
                    await Task.Delay(50, cancellation);
                    element = ElementComposition.GetElementVisual(host);
                }
                var compositor = element?.Compositor ?? throw new InvalidOperationException("No hay compositor para el grupo.");
                gpu = new GpuGroupSurface(width, height)
                { TransitionDesignWidth = sequence.Width, TransitionDesignHeight = sequence.Height };
                drawing = _reuseDrawingSurfaces ? TakeDrawingSurface(compositor) : compositor.CreateDrawingSurface();
                var visual = compositor.CreateSurfaceVisual();
                visual.Surface = drawing;
                visual.Opacity = 0;
                ElementComposition.SetElementChildVisual(host, visual);
                await gpu.AttachAsync(compositor, drawing);
                group = new GroupLayer { Host = host, Drawing = drawing, Compositor = compositor, Visual = visual, Gpu = gpu };
            }
            catch
            {
                ElementComposition.SetElementChildVisual(host, null);
                gpu?.Dispose(); drawing?.Dispose(); NestedLayerHost.Children.Remove(host);
                throw;
            }
        }
        var current = group!;
        current.Gpu.AllowSpareGroup = _previewCacheLimit - DrawingCacheBytes -
            (_strictPreviewCache ? ReaderCacheBytes : 0) >= 16 * PreviewCacheBudget.MiB;
        current.Gpu.TransitionDesignWidth = sequence.Width;
        current.Gpu.TransitionDesignHeight = sequence.Height;
        var tree = NestedRenderTree.Build(layers, sequence);
        var resourcePath = ProjectController.Instance?.ResourceProjectPath;
        var gizmoClip = _gizmoPointer != null ? _gizmoClipId : null;
        var gizmoState = _gizmoPreviewState;
        current.Gpu.MasksForClip = (clip, time) => GpuEffectProfile.ResolveMaskGroups(project, clip,
            KeyframeAnimation.EvaluateEffects(clip, time), time,
            clip.SourceIn.Seconds + Math.Max(0, time - clip.TimelineStart.Seconds) * clip.Speed.Seconds,
            resourcePath);
        current.Gpu.LutPathForClip = clip => GpuLutEffect.ResolvePath(project, clip,
            resourcePath);
        current.Gpu.VisualOverrideForClip = clip => clip.Id == gizmoClip ? gizmoState : null;
        var frames = new Dictionary<string, GpuFrameReference>(StringComparer.Ordinal);
        foreach (var layer in _nestedLayers)
            if (layer.Gpu?.TryGetCurrentFrame(out var frame) == true ||
                layer.Mgt?.TryGetCurrentFrame(out frame) == true)
                frames.TryAdd(layer.ClipId, frame);
        try
        {
            var updateStarted = Stopwatch.GetTimestamp();
            var reuseBefore = current.Gpu.ReusedGroupTargets;
            var rendering = current.Gpu.RenderAsync(tree, clipId => frames.TryGetValue(clipId, out var frame) ? frame : null,
                cancellation);
            if (_experimentalReaderPolling && _nestedLayers.Any(layer => layer.Gpu?.ShouldPollMediaEngine == true))
            {
                while (!rendering.IsCompleted && _transport?.IsPlaying == true && !cancellation.IsCancellationRequested)
                {
                    if (await Task.WhenAny(rendering, Task.Delay(8, cancellation)) == rendering) break;
                    if (_transport?.IsPlaying != true || cancellation.IsCancellationRequested) break;
                    foreach (var layer in _nestedLayers)
                    {
                        if (layer.Gpu is not { ShouldPollMediaEngine: true } reader) continue;
                        try
                        {
                            reader.PollMediaEngineDuringPresentation();
                            _transport?.Diagnostics.Current?.Count("media_engine_poll_attempts");
                        }
                        catch (Exception error)
                        {
                            _transport?.Diagnostics.Current?.RecordFailure("reader_poll_failed", error.Message);
                        }
                    }
                }
            }
            await rendering;
            _lastGroupUpdate = Stopwatch.GetElapsedTime(updateStarted);
            _transport?.Diagnostics.Current?.RecordGroupTargets(current.Gpu.GroupTargetCount, current.Gpu.GroupTextureCount, width, height);
            if (current.Gpu.ReusedGroupTargets > reuseBefore)
                _transport?.Diagnostics.Current?.Count("group_targets_reused");
        }
        catch
        {
            if (replacement)
            {
                current.Dispose();
                NestedLayerHost.Children.Remove(current.Host);
            }
            throw;
        }
        current.Fit(NestedLayerHost.Bounds.Width, NestedLayerHost.Bounds.Height);
        current.Visual.Opacity = 1;
        if (replacement)
        {
            ReleaseGroupLayer(retainDrawing: true);
            _groupLayer = current;
            _transport?.Diagnostics.Current?.Count("composition_surface_swaps");
        }
        _lastGroupReplaced = replacement;
        _transport?.Diagnostics.Current?.RecordMonitorSurface(width, height, PreviewUserSettings.QualityIndex,
            _transport.IsPlaying);
        UpdateDynamicResolutionLabel();
        foreach (var layer in _nestedLayers) if (layer.Visual != null) layer.Visual.Opacity = 0;
    }

    private void ReleaseGroupLayer(bool retainDrawing = false)
    {
        if (_groupLayer == null) return;
        var group = _groupLayer;
        _groupLayer = null;
        var bytes = (long)group.Gpu.Width * group.Gpu.Height * 4;
        var keepDrawing = _reuseDrawingSurfaces && retainDrawing && _attached && !group.Gpu.PresentationFailed &&
            bytes <= _previewCacheLimit;
        if (keepDrawing)
        {
            while (_idleDrawings.Count >= 2 || DrawingCacheBytes + bytes > _previewCacheLimit)
                ReleaseIdleDrawing();
            _idleDrawings.Add((group.Compositor, group.Drawing, bytes));
            MemoryDiagnostics.DrawingCached(bytes);
        }
        group.Release(keepDrawing);
        NestedLayerHost.Children.Remove(group.Host);
        if (keepDrawing) TrimPreviewCache();
        _transport?.Diagnostics.Current?.RecordMonitorSurface(0, 0, PreviewUserSettings.QualityIndex,
            _transport.IsPlaying);
        UpdateDynamicResolutionLabel();
    }

    private bool _gizmoGroupRendering;
    private bool _gizmoGroupPending;

    private async Task RefreshGizmoGroupAsync()
    {
        if (_gizmoGroupRendering) { _gizmoGroupPending = true; return; }
        if (_groupLayer == null) return;
        if (_busy) { _gizmoGroupPending = true; return; }
        _gizmoGroupRendering = true;
        try
        {
            do
            {
                _gizmoGroupPending = false;
                var project = ProjectController.Instance?.CurrentProject;
                if (project == null || _gizmoPointer == null) break;
                var layers = SubtitleRenderPlan.At(project, _requestedTime, "video");
                await RenderGroupAsync(project, layers);
            }
            while (_gizmoGroupPending);
        }
        catch (Exception ex) { ProjectController.Instance?.ReportStatus("Transformación: " + ex.Message); }
        finally
        {
            _gizmoGroupRendering = false;
            if (_releaseWhenIdle)
            {
                _releaseWhenIdle = false;
                ReleaseNestedLayers();
                if (_attached) QueueRefresh();
            }
            if (_gizmoPointer == null || _refreshAgain)
            {
                _refreshAgain = false;
                QueueRefresh();
            }
        }
    }
}

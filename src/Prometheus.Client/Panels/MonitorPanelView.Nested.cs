using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Rendering.Composition;
using Prometheus.Client.Services;
using Prometheus.Core.Model;
using Prometheus.Core.Storage;
using Prometheus.Core.Timeline;

namespace Prometheus.Client.Panels;

public partial class MonitorPanelView
{
    private sealed class NestedLayer : IDisposable
    {
        public required string Path { get; init; }
        public required string ClipId { get; init; }
        public required int PreviewEdge { get; init; }
        public bool FrameLocked { get; init; }
        public required DateTime SourceWriteTimeUtc { get; init; }
        public required Control Host { get; init; }
        public required int SourceIndex { get; set; }
        public GpuVideoSurface? Gpu { get; set; }
        public required string AssetId { get; init; }
        public MgtLiveGpuSurface? Mgt { get; set; }
        public CompositionDrawingSurface? Drawing { get; init; }
        public CompositionSurfaceVisual? Visual { get; init; }
        public bool Failed { get; set; }
        public DateTime? NotReadySince { get; set; }
        public bool Speculative { get; set; }
        public bool PreviewProxy { get; init; }
        public long CacheBytes => Gpu?.PreviewCacheBytes ??
            (Mgt is { } mgt ? PreviewCacheBudget.MgtBytes(mgt.Width, mgt.Height) : 0);

        public void Fit(ClipVisualState state)
        {
            var surface = Host.Parent as Control;
            if (surface == null) return;
            var areaW = surface.Bounds.Width;
            var areaH = surface.Bounds.Height;
            var sourceW = Gpu?.Width ?? Mgt?.Width ?? 1;
            var sourceH = Gpu?.Height ?? Mgt?.Height ?? 1;
            if (areaW <= 0 || areaH <= 0 || sourceW <= 0 || sourceH <= 0) return;
            var rect = PreviewGeometry.PlaceLayer(areaW, areaH, sourceW, sourceH, state);
            var width = rect.Width;
            var height = rect.Height;
            var left = rect.X;
            var top = rect.Y;
            Host.Opacity = Math.Clamp(state.Opacity, 0, 1);
            if (Visual != null)
            {
                var anchorX = state.FlipX ? 1 - state.AnchorX : state.AnchorX;
                var anchorY = state.FlipY ? 1 - state.AnchorY : state.AnchorY;
                var centerToAnchorX = (anchorX - 0.5) * width;
                var centerToAnchorY = (anchorY - 0.5) * height;
                var rotated = PreviewGeometry.RotateDelta(centerToAnchorX, centerToAnchorY,
                    state.RotationDegrees);
                Visual.Size = new(width, height);
                Visual.Offset = new Vector3D(left + centerToAnchorX - rotated.X,
                    top + centerToAnchorY - rotated.Y, 0);
                Visual.CenterPoint = new Vector3D(width / 2, height / 2, 0);
                Visual.Scale = new Vector3D(state.FlipX ? -1 : 1, state.FlipY ? 1 : -1, 1);
                Visual.RotationAngle = (float)(state.RotationDegrees * Math.PI / 180);
            }
        }

        public void Dispose()
        {
            ElementComposition.SetElementChildVisual(Host, null);
            Gpu?.Dispose();
            if (Mgt != null) RetireMgt(Mgt);
            Drawing?.Dispose();
        }
    }

    private readonly bool _groupOnlyPresentation = Environment.GetEnvironmentVariable("PROMETHEUS_O3_GROUP_ONLY_PRESENTATION") == "1";
    private readonly List<NestedLayer> _nestedLayers = new();
    private readonly record struct SourceKey(string AssetId, string Path, int Edge, bool FrameLocked, DateTime Modified);
    private readonly List<(string ClipId, SourceKey Key, MgtLiveGpuSurface Surface)> _idleMgtScenes = new();
    private readonly List<(SourceKey Key, GpuVideoSurface Surface)> _idleVideoReaders = new();
    private readonly Dictionary<string, DateTime> _sourceRetryAfter = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Path, DateTime Modified, bool FrameLocked), string> _opaqueSoftwareFallbacks = new();
    private string? _nestedSignature;
    private readonly bool _recoverPendingNativeSeek = Environment.GetEnvironmentVariable("PROMETHEUS_O1_PENDING_SEEK_RECOVERY") == "1";
    private readonly bool _experimentalNativeStallFallback = Environment.GetEnvironmentVariable("PROMETHEUS_O2_NATIVE_STALL_FALLBACK") switch
    {
        "1" => true,
        "0" => false,
        _ => Environment.GetEnvironmentVariable("PROMETHEUS_O2_PRESENTATION_DXGI") == "1"
    };

    private static void RetireMgt(MgtLiveGpuSurface surface)
    {
        surface.Detach();
        _ = Task.Run(surface.Dispose);
    }

    private void RetainLayerSource(NestedLayer layer)
    {
        if (layer.Failed || File.GetLastWriteTimeUtc(layer.Path) != layer.SourceWriteTimeUtc) return;
        if (layer.CacheBytes > _previewCacheLimit)
        {
            _transport?.Diagnostics.Current?.Count("cache_oversized_skipped");
            return;
        }
        var key = new SourceKey(layer.AssetId, layer.Path, layer.PreviewEdge, layer.FrameLocked, layer.SourceWriteTimeUtc);
        if (layer.Mgt is { } mgt)
        {
            layer.Mgt = null;
            mgt.Detach();
            var previous = _idleMgtScenes.FindIndex(item => item.Key == key);
            if (previous >= 0)
            {
                RetireMgt(_idleMgtScenes[previous].Surface);
                _idleMgtScenes.RemoveAt(previous);
            }
            _idleMgtScenes.Add((layer.ClipId, key, mgt));
            if (_idleMgtScenes.Count > 3)
            {
                RetireMgt(_idleMgtScenes[0].Surface);
                _idleMgtScenes.RemoveAt(0);
            }
        }
        else if (layer.Gpu is { } gpu && gpu.PrepareForReuse())
        {
            layer.Gpu = null;
            // Keep at most one idle alpha decoder with its CPU frames and textures.
            var previous = _idleVideoReaders.FindIndex(item => item.Key == key ||
                gpu.HasReusableMovAlpha && item.Surface.HasReusableMovAlpha);
            if (previous >= 0)
            {
                _idleVideoReaders[previous].Surface.Dispose();
                _idleVideoReaders.RemoveAt(previous);
            }
            _idleVideoReaders.Add((key, gpu));
            if (_idleVideoReaders.Count > 3)
            {
                _idleVideoReaders[0].Surface.Dispose();
                _idleVideoReaders.RemoveAt(0);
            }
        }
        TrimPreviewCache();
    }

    private MgtLiveGpuSurface? TakeMgtScene(string clipId, SourceKey key)
    {
        var index = _idleMgtScenes.FindIndex(item => item.Key == key);
        if (index < 0) return null;
        var cached = _idleMgtScenes[index];
        _idleMgtScenes.RemoveAt(index);
        if (cached.ClipId != clipId) cached.Surface.ResetSceneForClip();
        return cached.Surface;
    }

    private GpuVideoSurface? TakeVideoReader(SourceKey key)
    {
        var index = _idleVideoReaders.FindIndex(item => item.Key == key);
        if (index < 0) return null;
        var surface = _idleVideoReaders[index].Surface;
        _idleVideoReaders.RemoveAt(index);
        return surface;
    }

    private static void ConfigureLayerEffects(GpuVideoSurface gpu, Clip clip, double time,
        double sourceSeconds, Project project)
    {
        GpuEffectProfile.Configure(gpu, project, clip, time, sourceSeconds,
            ProjectController.Instance?.ResourceProjectPath);
    }

    private sealed record PreviewInput(NestedRenderLayer Layer, string Path, int Edge, bool FrameLocked)
    {
        internal string Key => LayerKey(Layer.Clip.Id, Path, Edge, FrameLocked);
        internal bool Proxy { get; init; }
    }

    private PreviewInput? DescribePreviewInput(Project project, NestedRenderLayer layer)
    {
        var path = TextMediaService.Resolve(project, layer.Clip);
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        var proxy = FindPreviewProxy(project, layer, path);
        return new(layer, proxy ?? path, proxy == null ? SourcePreviewEdge(project, layer, path) : 0,
            UsesFrameLockedPreview(project, layer)) { Proxy = proxy != null };
    }

    private async Task<bool> ShowNestedLayersAsync(Project project, IReadOnlyList<NestedRenderLayer> layers,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var valid = layers.Select(layer => DescribePreviewInput(project, layer)).OfType<PreviewInput>().ToList();
        if (valid.Count != layers.Count && layers.Any(layer => layer.Transition != null))
        {
            ProjectController.Instance?.ReportPlaybackFailure(project.Id, "transition", "Falta un medio de vídeo para la transición.");
            return false;
        }
        var measurement = _transport?.IsPlaying == true ? _transport.Diagnostics.Current : null;
        var renderLayers = valid.Select(item => item.Layer).ToArray();
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        // Publish a complete GPU composition, even when its layer topology changes.
        // Independent Avalonia surfaces can otherwise reveal an incomplete lower layer.
        var signature = project.Id + ":" + string.Join("|", valid.Select(x =>
            x.Key + ":" + File.GetLastWriteTimeUtc(x.Path).Ticks +
            ":" + string.Join(".", x.Layer.OrderPath)));
        if (valid.Any(item => _sourceRetryAfter.TryGetValue(item.Layer.Clip.Id, out var retryAt) && DateTime.UtcNow < retryAt))
        {
            return false;
        }
        if (_nestedSignature != signature)
        {
            if (_transport?.IsPlaying == true)
            {
                // The last complete frame lives in the separate group surface.
                // Readers from clips that left the scene can be lent to the next cut.
                var currentClips = valid.Select(item => item.Layer.Clip.Id).ToHashSet();
                foreach (var old in _nestedLayers.Where(layer => layer.Failed || !currentClips.Contains(layer.ClipId)).ToArray())
                {
                    RetainLayerSource(old);
                    old.Dispose();
                    NestedLayerHost.Children.Remove(old.Host);
                    _nestedLayers.Remove(old);
                }
                _nestedSignature = null;
            }
            // Start every missing input for this position together. A late source should
            // not keep the subsequent sources from opening.
            if (_transport?.IsPlaying == true && valid.Count <= MaxPreparedLayers)
            {
                var required = valid.Select(item => item.Key).ToHashSet();
                var waiting = false;
                foreach (var item in valid)
                {
                    if (_nestedLayers.Any(entry => !entry.Failed && LayerKey(entry) == item.Key) ||
                        _preparedLayers.Any(entry => !entry.Failed && LayerKey(entry) == item.Key)) continue;
                    StartPrewarm(project, item, required);
                    waiting |= _warmingLayers.ContainsKey(item.Key);
                }
                if (waiting)
                {
                    measurement?.Count("preparing_layers");
                    return false;
                }
            }

            var pending = new Task<NestedLayer>[valid.Count];
            var created = new List<Task<NestedLayer>>();
            var usedPrepared = new List<NestedLayer>();
            var reused = new HashSet<NestedLayer>();
            try
            {
                for (var sourceIndex = 0; sourceIndex < valid.Count; sourceIndex++)
                {
                    var input = valid[sourceIndex];
                    var (layer, path, edge, frameLocked) = input;
                    var modified = File.GetLastWriteTimeUtc(path);
                    var existing = _nestedLayers.FirstOrDefault(item => item.ClipId == layer.Clip.Id &&
                        item.Path == path && item.PreviewEdge == edge && item.FrameLocked == frameLocked &&
                        item.SourceWriteTimeUtc == modified &&
                        !item.Failed && !reused.Contains(item));
                    if (existing != null)
                    {
                        reused.Add(existing);
                        pending[sourceIndex] = Task.FromResult(existing);
                        continue;
                    }

                    var prepared = _preparedLayers.FirstOrDefault(item => LayerKey(item) == input.Key &&
                        item.SourceWriteTimeUtc == modified && !item.Failed && !reused.Contains(item));
                    if (prepared != null)
                    {
                        reused.Add(prepared);
                        pending[sourceIndex] = Task.FromResult(prepared);
                        usedPrepared.Add(prepared);
                        continue;
                    }
                    var creation = CreateLayerAsync(project, input, sourceIndex, false, cancellation);
                    pending[sourceIndex] = creation;
                    created.Add(creation);
                }
                var next = await Task.WhenAll(pending);
                cancellation.ThrowIfCancellationRequested();
                foreach (var entry in next)
                    _sourceRetryAfter.Remove(entry.ClipId);
                if (!IsCurrentScene(project, layers))
                {
                    foreach (var task in created.Where(task => task.IsCompletedSuccessfully))
                    {
                        if (ReferenceEquals(ProjectController.Instance?.CurrentProject, project))
                            RetainLayerSource(task.Result);
                        task.Result.Dispose();
                        NestedLayerHost.Children.Remove(task.Result.Host);
                    }
                    return false;
                }
                foreach (var entry in usedPrepared) _preparedLayers.Remove(entry);
                foreach (var old in _nestedLayers.Where(item => !next.Contains(item)))
                {
                    if (!UsesAutoPreview || (_transport?.IsPlaying != true && old.PreviewEdge > 0) ||
                        !next.Any(item => item.ClipId == old.ClipId &&
                            item.Path == old.Path && item.PreviewEdge != old.PreviewEdge))
                        RetainLayerSource(old);
                    old.Dispose();
                    NestedLayerHost.Children.Remove(old.Host);
                }
                _nestedLayers.Clear();
                _nestedLayers.AddRange(next);
                _nestedSignature = signature;
                for (var index = 0; index < _nestedLayers.Count; index++)
                {
                    _nestedLayers[index].SourceIndex = index;
                    _nestedLayers[index].Host.ZIndex = index;
                }
            }
            catch (Exception ex)
            {
                foreach (var task in created.Where(task => task.IsCompletedSuccessfully))
                {
                    var entry = task.Result;
                    entry.Dispose();
                    NestedLayerHost.Children.Remove(entry.Host);
                }
                cancellation.ThrowIfCancellationRequested();
                var failedIndex = Array.FindIndex(pending, task => task?.IsFaulted == true);
                if (failedIndex >= 0 && valid[failedIndex].Proxy)
                {
                    RejectPreviewProxy(valid[failedIndex].Path);
                    return false;
                }
                foreach (var item in valid)
                    _sourceRetryAfter[item.Layer.Clip.Id] = DateTime.UtcNow.AddSeconds(1);
                if (!IsCurrentScene(project, layers)) return false;
                measurement?.RecordFailure("layer_open_failed", ex.Message);
                var failed = failedIndex >= 0 ? valid[failedIndex].Layer : null;
                ProjectController.Instance?.ReportPlaybackFailure(project.Id, failed?.Clip.Id ?? "layer", ex.Message,
                    failed?.Containers.FirstOrDefault()?.Id ?? failed?.Clip.Id);
                return false;
            }
        }
        var results = new Task<bool>[_nestedLayers.Count];
        for (var index = 0; index < _nestedLayers.Count; index++)
        {
            var entry = _nestedLayers[index];
            var layer = valid[index].Layer;
            entry.Fit(DynamicMotionEffect.Evaluate(layer.Clip, layer.LocalTimelineSeconds));
            results[index] = PresentEntryAsync(entry, layer);
        }
        var allReady = (await Task.WhenAll(results)).All(ready => ready);
        cancellation.ThrowIfCancellationRequested();
        if (allReady && !IsCurrentScene(project, layers))
        {
            measurement?.Count("scene_superseded");
            return false;
        }
        if (allReady)
        {
            try
            {
                await RenderGroupAsync(project, renderLayers, cancellation);
                if (valid.Any(item => item.Proxy)) measurement?.Count("alpha_proxy_composed");
            }
            catch (Exception ex)
            {
                cancellation.ThrowIfCancellationRequested();
                allReady = false;
                measurement?.RecordFailure("composition_failed", ex.Message);
                // A rejected dynamic resolution change leaves the last published surface visible.
                if (!UsesDynamicPreview && !UsesAutoPreview) ReleaseGroupLayer();
                ProjectController.Instance?.ReportPlaybackFailure(project.Id, "gpu", "Composición GPU · " + ex.Message);
            }
        }
        _previewLoad.Observe(_transport?.IsPlaying == true && PreviewUserSettings.QualityIndex == PreviewUserSettings.HighQualityIndex &&
            renderLayers.Length >= 3, allReady, System.Diagnostics.Stopwatch.GetElapsedTime(started), PreviewFps);
        SetImage(null, valid.Count == 0 ? "Sin imagen en esta posición" : null);
        return allReady;

        async Task<bool> PresentEntryAsync(NestedLayer entry, NestedRenderLayer layer)
        {
            if ((entry.Gpu != null || entry.Mgt != null) && !entry.Failed)
            {
                try
                {
                    if (entry.Gpu != null) ConfigureLayerEffects(entry.Gpu, layer.Clip,
                        layer.LocalTimelineSeconds, layer.SourceSeconds, project);
                    if (entry.Mgt != null) entry.Mgt.SubtitleScene = SubtitleRenderPlan.Request(project, layer.Clip);
                    cancellation.ThrowIfCancellationRequested();
                    var reader = UsesAutoPreview && entry.Gpu?.HasReusableMovAlpha == true ? entry.Gpu : null;
                    var frameBefore = reader?.SoftwareFrameVersion;
                    var mediaFrameBefore = measurement != null ? entry.Gpu?.MediaEngineFrame : null;
                    var softwareFrameBefore = measurement != null ? entry.Gpu?.SoftwareFrame : null;
                    var readStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                    // A cancelled MGT wire request retires its worker. Allow a current
                    // request to finish, then discard this entire preview before composing it.
                    var ready = await PresentLayerAsync(entry, layer, updateVisual: false,
                        entry.Mgt == null ? cancellation : CancellationToken.None);
                    cancellation.ThrowIfCancellationRequested();
                    if (ready && measurement != null && entry.Gpu?.MediaEngineFrame is { } mediaFrame)
                        measurement.RecordMediaEngineSample(layer.SourceSeconds, mediaFrame.Seconds,
                            mediaFrameBefore?.Version != mediaFrame.Version);
                    if (TryRecoverNativeStall(entry, ready, measurement)) return false;
                    if (ready && measurement != null && entry.Gpu?.SoftwareFrame is { } softwareFrame)
                        measurement.RecordSoftwareSample(layer.SourceSeconds, softwareFrame.Seconds,
                            softwareFrameBefore?.Version != softwareFrame.Version, entry.Gpu.NativeReaderFallback);
                    if (ready && reader != null && reader.SoftwareFrameVersion != frameBefore)
                        ObservePreviewReader(entry, reader, System.Diagnostics.Stopwatch.GetElapsedTime(readStarted),
                            project.ActiveSequence!.Fps.Seconds,
                            layer.Clip.Speed.Seconds * (_transport?.PreviewSpeed ?? 1), measurement);
                    if (ready) entry.NotReadySince = null;
                    else
                    {
                        measurement?.Count("source_wait");
                        entry.NotReadySince ??= DateTime.UtcNow;
                        if (DateTime.UtcNow - entry.NotReadySince > TimeSpan.FromSeconds(4))
                            throw new TimeoutException("El lector dejó de entregar fotogramas; se volverá a preparar el medio.");
                    }
                    return ready;
                }
                catch (Exception ex)
                {
                    if (ex is OperationCanceledException) cancellation.ThrowIfCancellationRequested();
                    entry.Failed = true;
                    _nestedSignature = null;
                    if (entry.PreviewProxy)
                    {
                        RejectPreviewProxy(entry.Path);
                        return false;
                    }
                    measurement?.RecordFailure("source_failed", ex.Message);
                    _sourceRetryAfter[entry.ClipId] = DateTime.UtcNow.AddSeconds(1);
                    if (entry.Visual != null) entry.Visual.Opacity = 0;
                    if (IsCurrentScene(project, layers))
                        ProjectController.Instance?.ReportPlaybackFailure(project.Id, layer.Clip.Id, ex.Message,
                            layer.Containers.FirstOrDefault()?.Id ?? layer.Clip.Id);
                }
                return false;
            }
            return false;
        }
    }

    private bool TryRecoverNativeStall(NestedLayer entry, bool ready, PlaybackDiagnostics.Run? measurement)
    {
        // The native clock can advance while the published image remains stuck on an
        // old keyframe. Recover only sustained delay of high-rate native readers.
        if (!_experimentalNativeStallFallback || !_experimentalSoftwarePlayback || _transport?.IsPlaying != true ||
            entry.Gpu is not { HighRateNativePreview: true } reader) return false;
        var pendingTooLong = _recoverPendingNativeSeek && !ready && entry.NotReadySince is { } started &&
            DateTime.UtcNow - started >= TimeSpan.FromSeconds(0.75);
        if (!(ready && reader.HighRateNativeStalled) && !pendingTooLong) return false;
        var key = (entry.Path, entry.SourceWriteTimeUtc, entry.FrameLocked);
        if (!_opaqueSoftwareFallbacks.TryAdd(key, GpuVideoSurface.NativeStallFallbackReason)) return false;
        foreach (var active in _nestedLayers.Where(item => item.Path == entry.Path &&
            item.SourceWriteTimeUtc == entry.SourceWriteTimeUtc && item.FrameLocked == entry.FrameLocked &&
            item.Gpu is { UsesOpaqueSoftwareReader: false })) active.Failed = true;
        ResetPrewarm();
        foreach (var cached in _idleVideoReaders.Where(item => item.Key.Path == entry.Path &&
            item.Key.Modified == entry.SourceWriteTimeUtc && item.Key.FrameLocked == entry.FrameLocked &&
            !item.Surface.UsesOpaqueSoftwareReader).ToArray())
        {
            cached.Surface.Dispose();
            _idleVideoReaders.Remove(cached);
        }
        _nestedSignature = null;
        measurement?.Count("native_stall_fallback");
        return true;
    }

    private bool IsCurrentScene(Project project, IReadOnlyList<NestedRenderLayer> layers)
    {
        if (!_attached || !ReferenceEquals(ProjectController.Instance?.CurrentProject, project)) return false;
        var latest = SubtitleRenderPlan.At(project, _requestedTime, "video");
        return latest.Count == layers.Count && latest.Zip(layers).All(pair =>
            pair.First.Clip.Id == pair.Second.Clip.Id && pair.First.OrderPath.SequenceEqual(pair.Second.OrderPath) &&
            pair.First.Transition?.Window.Transition.Id == pair.Second.Transition?.Window.Transition.Id);
    }

    private async Task<NestedLayer> CreateLayerAsync(Project project, PreviewInput input,
        int sourceIndex, bool warmup, CancellationToken cancellation)
    {
        var (layer, path, edge, frameLocked) = input;
        GpuVideoSurface? gpu = null;
        MgtLiveGpuSurface? mgt = null;
        CompositionDrawingSurface? drawing = null;
        var host = new Border { Background = Brushes.Transparent, IsHitTestVisible = false };
        NestedLayerHost.Children.Add(host);
        try
        {
            var sourceWriteTime = File.GetLastWriteTimeUtc(path);
            var asset = SubtitleRenderPlan.Asset(project, layer.Clip) ?? throw new InvalidOperationException("Falta la fuente visual.");
            var measurement = _transport?.Diagnostics.Current;
            var sourceKey = new SourceKey(asset.Id, path, edge, frameLocked, sourceWriteTime);
            var fallbackKey = (path, sourceWriteTime, frameLocked);
            if (asset.Source.Kind == "mgt")
            {
                mgt = TakeMgtScene(layer.Clip.Id, sourceKey);
                if (mgt == null)
                {
                    measurement?.Count("mgt_opened");
                    mgt = await MgtLiveGpuSurface.StartAsync(asset, edge, cancellation, path);
                }
                else measurement?.Count("mgt_reused");
            }
            else
            {
                gpu = TakeVideoReader(sourceKey);
                if (gpu == null)
                {
                    measurement?.Count("reader_opened");
                    var fallback = _experimentalSoftwarePlayback ? _opaqueSoftwareFallbacks.GetValueOrDefault(fallbackKey) : null;
                    gpu = await Task.Run(() => new GpuVideoSurface(path, IsStill(path), edge, layer.SourceSeconds,
                        exactDecode: frameLocked, nativeReaderFallbackHint: fallback), cancellation);
                    if (_experimentalSoftwarePlayback && gpu.UsesOpaqueSoftwareReader && gpu.NativeReaderFallback is { } reason)
                        _opaqueSoftwareFallbacks[fallbackKey] = reason;
                }
                else measurement?.Count("reader_reused");
            }
            cancellation.ThrowIfCancellationRequested();
            if (gpu != null)
            {
                var stream = asset.Streams.Find(item => item.Kind == "video" && item.Id == layer.Clip.StreamId)
                    ?? asset.Streams.Find(item => item.Kind == "video");
                gpu.ConfigureMediaEnginePolling(gpu.SourceFrameRate ?? stream?.NominalFps.Seconds ?? 0);
            }
            gpu?.PauseForWarmup();
            CompositionSurfaceVisual? visual = null;
            // All preview frames are published by the group compositor. Hidden readers can stay offscreen.
            if (!_groupOnlyPresentation)
            {
                var element = ElementComposition.GetElementVisual(host);
                for (var attempt = 0; element == null && attempt < 20; attempt++)
                {
                    await Task.Delay(50, cancellation);
                    element = ElementComposition.GetElementVisual(host);
                }
                var compositor = element?.Compositor ?? throw new InvalidOperationException("No hay compositor para una capa.");
                drawing = compositor.CreateDrawingSurface();
                visual = compositor.CreateSurfaceVisual();
                visual.Surface = drawing;
                visual.Opacity = 0;
                ElementComposition.SetElementChildVisual(host, visual);
                if (gpu != null) await gpu.AttachAsync(compositor, drawing);
                else await mgt!.AttachAsync(compositor, drawing);
            }
            if (mgt != null) mgt.SubtitleScene = SubtitleRenderPlan.Request(project, layer.Clip);
            var entry = new NestedLayer { Path = path, AssetId = asset.Id, ClipId = layer.Clip.Id, PreviewEdge = edge, FrameLocked = frameLocked,
                SourceWriteTimeUtc = sourceWriteTime, PreviewProxy = input.Proxy,
                Host = host, SourceIndex = sourceIndex, Gpu = gpu, Mgt = mgt, Drawing = drawing, Visual = visual };
            entry.Fit(DynamicMotionEffect.Evaluate(layer.Clip, layer.LocalTimelineSeconds));
            if (gpu != null) ConfigureLayerEffects(gpu, layer.Clip, layer.LocalTimelineSeconds,
                layer.SourceSeconds, project);
            var ready = false;
            for (var attempt = 0; attempt < 100 && !ready; attempt++)
            {
                cancellation.ThrowIfCancellationRequested();
                ready = await PresentLayerAsync(entry, layer, updateVisual: false, cancellation, initial: true);
                if (!ready) await Task.Delay(40, cancellation);
            }
            if (!ready) throw new InvalidOperationException("El primer fotograma aún no está listo.");
            if (File.GetLastWriteTimeUtc(path) != sourceWriteTime)
                throw new IOException("El archivo cambió durante la preparación del fotograma.");
            if (warmup) gpu?.PauseForWarmup();
            return entry;
        }
        catch
        {
            ElementComposition.SetElementChildVisual(host, null);
            gpu?.Dispose();
            if (mgt != null) RetireMgt(mgt);
            drawing?.Dispose();
            NestedLayerHost.Children.Remove(host);
            throw;
        }
    }

    private static bool UsesFrameLockedPreview(Project project, NestedRenderLayer layer)
    {
        // Use one source clock before, during and after the transition so playback
        // does not have to replace a decoder at either end of the transition.
        var clipId = layer.Containers.Count == 0 ? layer.Clip.Id : layer.Containers[0].Id;
        return project.ActiveSequence?.VideoTransitions.Any(transition => transition.Mgt != null &&
            (transition.LeftClipId == clipId || transition.RightClipId == clipId)) == true;
    }

    private static bool IsMgt(Project project, Clip clip) =>
        SubtitleRenderPlan.Asset(project, clip)?.Source.Kind == "mgt";

    private async Task<bool> PresentLayerAsync(NestedLayer entry, NestedRenderLayer layer, bool updateVisual,
        CancellationToken cancellation = default, bool initial = false)
    {
        if (entry.Mgt != null && ProjectController.Instance is { } controller)
            return await entry.Mgt.PresentAsync(layer.SourceSeconds, layer.Clip.MgtOverrides,
                controller.CurrentProject, controller.ResourceProjectPath, exact: initial || _transport?.IsPlaying != true,
                cancellation: cancellation, updateVisual: updateVisual);
        return entry.Gpu != null && await entry.Gpu.PresentAsync(layer.SourceSeconds,
            (!initial || entry.Gpu.HasReusableMovAlpha || (_experimentalSoftwarePlayback && entry.Gpu.UsesOpaqueSoftwareReader)) && _transport?.IsPlaying == true,
            0.5 / Math.Max(1, ProjectController.Instance?.CurrentProject.ActiveSequence?.Fps.Seconds ?? 60),
            updateVisual, cancellation);
    }

    private static bool IsStill(string path) => new[] { ".png", ".jpg", ".jpeg", ".webp", ".bmp" }
        .Contains(System.IO.Path.GetExtension(path).ToLowerInvariant());

    private void ReleaseNestedLayers()
    {
        _rejectedPreviewProxies.Clear();
        _autoReaders.Clear();
        ResetPrewarm();
        ResetDynamicPreview();
        ReleaseActiveLayers();
        if (!_attached) while (ReleaseIdleDrawing()) { }
        foreach (var scene in _idleMgtScenes) RetireMgt(scene.Surface);
        _idleMgtScenes.Clear();
        foreach (var reader in _idleVideoReaders) reader.Surface.Dispose();
        _idleVideoReaders.Clear();
        _sourceRetryAfter.Clear();
        _opaqueSoftwareFallbacks.Clear();
        NestedLayerHost.Children.Clear();
        _layerProjectId = null;
    }

    private void ReleaseActiveLayers(bool retainSources = false)
    {
        ReleaseGroupLayer(retainDrawing: true);
        foreach (var layer in _nestedLayers)
        {
            if (retainSources) RetainLayerSource(layer);
            layer.Dispose();
            NestedLayerHost.Children.Remove(layer.Host);
        }
        _nestedLayers.Clear();
        _nestedSignature = null;
    }
}

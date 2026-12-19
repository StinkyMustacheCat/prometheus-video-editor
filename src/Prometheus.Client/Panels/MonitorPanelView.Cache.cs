using System;
using System.Diagnostics;
using System.Linq;
using Avalonia.Threading;
using Prometheus.Client.Services;

namespace Prometheus.Client.Panels;

public partial class MonitorPanelView
{
    private readonly bool _strictPreviewCache = Environment.GetEnvironmentVariable("PROMETHEUS_O3_CACHE_BUDGET") == "1";
    private readonly int? _previewCacheMaxMiB = int.TryParse(Environment.GetEnvironmentVariable("PROMETHEUS_O3_CACHE_MAX_MIB"), out var maxMiB) && maxMiB >= 0 ? maxMiB : null;
    private long _previewCacheLimit;
    private long _lastMemorySample;
    private readonly DispatcherTimer _idleCacheTimer = new() { Interval = TimeSpan.FromSeconds(2) };

    private void SampleIdleCache(object? sender, EventArgs args)
    {
        if (_attached && !_busy && !_gizmoGroupRendering && _transport?.IsPlaying != true && PreviewCacheBytes > 0)
            UpdatePreviewCacheBudget();
    }
    private long ReaderCacheBytes =>
        _idleVideoReaders.Sum(item => item.Surface.PreviewCacheBytes) +
        _idleMgtScenes.Sum(item => PreviewCacheBudget.MgtBytes(item.Surface.Width, item.Surface.Height)) +
        _preparedLayers.Where(item => item.Speculative).Sum(item => item.CacheBytes);
    private long PreviewCacheBytes => ReaderCacheBytes + DrawingCacheBytes +
        (_strictPreviewCache ? _groupLayer?.Gpu.SpareGroupBytes ?? 0 : 0);

    private void UpdatePreviewCacheBudget()
    {
        if (_lastMemorySample != 0 && Stopwatch.GetElapsedTime(_lastMemorySample).TotalSeconds < 2) return;
        _lastMemorySample = Stopwatch.GetTimestamp();
        var (usable, available) = ProcessingHardware.ReadPhysicalMemory();
        _previewCacheLimit = PreviewCacheBudget.Limit(usable, available);
        if (_strictPreviewCache && _previewCacheMaxMiB is int maxMiB)
            _previewCacheLimit = Math.Min(_previewCacheLimit, maxMiB * PreviewCacheBudget.MiB);
        TrimPreviewCache();
    }

    private void TrimPreviewCache()
    {
        var measurement = _transport?.Diagnostics.Current;
        var bytes = PreviewCacheBytes;
        while (bytes > _previewCacheLimit)
        {
            if (ReleaseIdleDrawing() || (_strictPreviewCache && _groupLayer?.Gpu.ReleaseSpareGroup() == true))
            {
                // Optional compositor resources were released first.
            }
            else if (_idleMgtScenes.Count > 0)
            {
                var scene = _idleMgtScenes[0].Surface;
                _idleMgtScenes.RemoveAt(0);
                RetireMgt(scene);
            }
            else if (_idleVideoReaders.Count > 0)
            {
                var video = _idleVideoReaders[0].Surface;
                _idleVideoReaders.RemoveAt(0);
                video.Dispose();
            }
            else
            {
                var prepared = _preparedLayers.First(item => item.Speculative);
                _preparedLayers.Remove(prepared);
                prepared.Dispose();
                NestedLayerHost.Children.Remove(prepared.Host);
            }
            measurement?.Count("cache_pressure_evicted");
            bytes = PreviewCacheBytes;
        }
        measurement?.RecordCache(bytes, _previewCacheLimit);
    }
}

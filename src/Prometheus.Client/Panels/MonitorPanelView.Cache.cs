using System.Diagnostics;
using System.Linq;
using Prometheus.Client.Services;

namespace Prometheus.Client.Panels;

public partial class MonitorPanelView
{
    private long _previewCacheLimit;
    private long _lastMemorySample;
    private long PreviewCacheBytes =>
        _idleVideoReaders.Sum(item => item.Surface.PreviewCacheBytes) +
        _idleMgtScenes.Sum(item => PreviewCacheBudget.MgtBytes(item.Surface.Width, item.Surface.Height)) +
        _preparedLayers.Where(item => item.Speculative).Sum(item => item.CacheBytes);

    private void UpdatePreviewCacheBudget()
    {
        if (_lastMemorySample != 0 && Stopwatch.GetElapsedTime(_lastMemorySample).TotalSeconds < 2) return;
        _lastMemorySample = Stopwatch.GetTimestamp();
        var (usable, available) = ProcessingHardware.ReadPhysicalMemory();
        _previewCacheLimit = PreviewCacheBudget.Limit(usable, available);
        TrimPreviewCache();
    }

    private void TrimPreviewCache()
    {
        var measurement = _transport?.Diagnostics.Current;
        var bytes = PreviewCacheBytes;
        while (bytes > _previewCacheLimit)
        {
            if (_idleMgtScenes.Count > 0)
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

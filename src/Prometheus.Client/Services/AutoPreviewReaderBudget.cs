using System;
using Prometheus.Core.Model;

namespace Prometheus.Client.Services;

/// <summary>Controls one software reader's output during playback.</summary>
internal sealed class AutoPreviewReaderBudget(int initialEdge)
{
    private TimeSpan? _lastSample, _slowSince, _fastSince;
    private int _slowSamples, _fastSamples;

    internal int Edge { get; private set; } = initialEdge;

    internal static int InitialEdge(string path, StreamInfo? stream, int visibleEdge)
    {
        if (stream?.Width is not > 0 || stream.Height is not > 0 ||
            !GpuVideoSurface.IsPackedMovAlpha(path, stream.Codec, stream.PixelFormat)) return 0;
        // Bound cold-start BGRA traffic for the same large input class as the ProRes stride.
        var fps = stream.NominalFps.Seconds > 0 ? stream.NominalFps.Seconds : 60;
        return stream.Width.Value * (double)stream.Height.Value * fps > 150_000_000
            ? visibleEdge <= 640 ? 640 : 1280
            : 0;
    }

    internal void ResetEvidence()
    {
        _lastSample = _slowSince = _fastSince = null;
        _slowSamples = _fastSamples = 0;
    }

    internal void Observe(TimeSpan now, TimeSpan work, double targetFps, int sourceEdge)
    {
        if (sourceEdge <= 640) return;
        if (_lastSample is { } previous && now - previous > TimeSpan.FromMilliseconds(900))
            ResetEvidence();
        _lastSample = now;
        var interval = 1 / Math.Max(1, targetFps);
        if (work.TotalSeconds > interval * 1.12)
        {
            _fastSince = null;
            _fastSamples = 0;
            _slowSince ??= now;
            _slowSamples++;
            if (Edge != 640 && _slowSamples >= 3 && now - _slowSince.Value >= TimeSpan.FromMilliseconds(350))
            {
                Edge = Edge == 0 && sourceEdge > 1280 && work.TotalSeconds < interval * 3 ? 1280 : 640;
                ResetEvidence();
            }
            return;
        }

        _slowSince = null;
        _slowSamples = 0;
        var next = Edge == 640 && sourceEdge > 1280 ? 1280 : 0;
        var scale = (next == 0 ? sourceEdge : next) / (double)Math.Max(1, Edge);
        if (Edge == 0 || work.TotalSeconds * scale * scale >= interval * .85)
        {
            _fastSince = null;
            _fastSamples = 0;
            return;
        }

        _fastSince ??= now;
        _fastSamples++;
        if (_fastSamples >= 8 && now - _fastSince.Value >= TimeSpan.FromSeconds(3))
        {
            Edge = next;
            ResetEvidence();
        }
    }
}

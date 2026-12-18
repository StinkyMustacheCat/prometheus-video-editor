using System;

namespace Prometheus.Client.Services;

internal sealed class MediaEnginePollingPolicy
{
    private double _lateFrameThreshold = 0.12;
    private int _lateSamples;

    internal bool Active { get; private set; }

    internal void SetFrameRate(double framesPerSecond)
    {
        _lateFrameThreshold = double.IsFinite(framesPerSecond) && framesPerSecond > 0
            ? Math.Max(0.12, 1.5 / framesPerSecond)
            : 0.12;
        Reset();
    }

    internal void Observe(double requestedSeconds, double decodedSeconds)
    {
        if (Active || !double.IsFinite(decodedSeconds)) return;
        var error = Math.Abs(requestedSeconds - decodedSeconds);
        _lateSamples = error >= _lateFrameThreshold ? _lateSamples + 1 : 0;
        // Keep polling for this playback session once a reader has shown sustained
        // delay. Switching it off as soon as a frame catches up would repeat the stall.
        if (_lateSamples >= 2 || error >= _lateFrameThreshold * 2)
            Active = true;
    }

    internal void Reset()
    {
        _lateSamples = 0;
        Active = false;
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

namespace Prometheus.Client.Services;

// Opt-in measurements. A completed composition means the monitor's GPU surface
// accepted the frame, not that the operating system displayed it at the next refresh.
internal sealed class PlaybackDiagnostics
{
    private readonly bool _enabled = Environment.GetEnvironmentVariable("PROMETHEUS_PLAYBACK_DIAGNOSTICS") == "1";
    private Run? _current;
    internal Run? Current => _enabled ? Volatile.Read(ref _current) : null;

    internal Run? Start(double position)
    {
        if (!_enabled) return null;
        Current?.Stop();
        var run = new Run(position);
        Volatile.Write(ref _current, run);
        return run;
    }

    internal object Describe() => Current?.Describe() ?? new { enabled = _enabled };

    internal sealed class Run
    {
        private readonly object _gate = new();
        private readonly long _started = Stopwatch.GetTimestamp();
        private readonly List<double> _frameIntervals = new();
        private readonly List<double> _compositionSamples = new();
        private readonly List<double> _refreshSamples = new();
        private readonly List<double> _groupUpdateSamples = new();
        private readonly List<double> _presentationWaitSamples = new();
        private readonly List<double> _presentationQueueSamples = new();
        private readonly List<double> _presentationServerSamples = new();
        private readonly List<double> _presentationResumeSamples = new();
        private string[]? _presentationSurfaces;
        private readonly List<double> _outsideGroupSamples = new();
        private readonly List<double> _mediaEngineFrameErrors = new();
        private readonly List<double> _softwareFrameErrors = new();
        private readonly HashSet<string> _nativeReaderFallbacks = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _counts = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _compositionSizes = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _readerSizes = new(StringComparer.Ordinal);
        private readonly List<object> _resolutionChanges = new();
        private (int Width, int Height) _lastSize;
        private (int Width, int Height, int Quality, bool Playing)? _monitorSurface;
        private double? _audio, _firstFrame, _lastFrame, _stopped;
        private long _lastFrameNumber = long.MinValue;
        private int _frames, _quality, _targetFps;
        private readonly double _start;
        private double _maxGap, _position, _totalCompositionWorkMs;
        private double _maxMediaEngineFrameError;
        private int _mediaEngineSamples, _mediaEngineNewFrames;
        private int _softwareSamples, _softwareNewFrames;
        private double _maxSoftwareFrameError;
        private string? _lastFailure;
        private long _cacheBytes, _cacheLimit, _cachePeak;
        private int _groupTargetCount;
        private int _groupTextureCount;
        private long _groupTargetBytes, _peakGroupTargetBytes;

        internal Run(double start)
        {
            _start = _position = start;
        }

        internal void Count(string item)
        {
            lock (_gate)
                if (_stopped == null) _counts[item] = _counts.GetValueOrDefault(item) + 1;
        }

        internal void AudioReady()
        {
            lock (_gate)
                if (_stopped == null) _audio ??= Elapsed();
        }

        internal void RecordFailure(string key, string message)
        {
            lock (_gate)
            {
                if (_stopped != null) return;
                _counts[key] = _counts.GetValueOrDefault(key) + 1;
                _lastFailure = message;
            }
        }

        internal void RecordReaderSize(int width, int height)
        {
            lock (_gate)
            {
                if (_stopped != null) return;
                var size = $"{width}x{height}";
                _readerSizes[size] = _readerSizes.GetValueOrDefault(size) + 1;
            }
        }

        internal void RecordMediaEngineSample(double requestedSeconds, double decodedSeconds, bool newFrame)
        {
            lock (_gate)
            {
                if (_stopped != null) return;
                _mediaEngineSamples++;
                if (newFrame) _mediaEngineNewFrames++;
                var milliseconds = Math.Abs(requestedSeconds - decodedSeconds) * 1000;
                _maxMediaEngineFrameError = Math.Max(_maxMediaEngineFrameError, milliseconds);
                if (_mediaEngineFrameErrors.Count < 3600) _mediaEngineFrameErrors.Add(milliseconds);
            }
        }

        internal void RecordSoftwareSample(double requestedSeconds, double decodedSeconds, bool newFrame, string? fallback)
        {
            lock (_gate)
            {
                if (_stopped != null) return;
                _softwareSamples++;
                if (newFrame) _softwareNewFrames++;
                var milliseconds = Math.Abs(requestedSeconds - decodedSeconds) * 1000;
                _maxSoftwareFrameError = Math.Max(_maxSoftwareFrameError, milliseconds);
                if (_softwareFrameErrors.Count < 3600) _softwareFrameErrors.Add(milliseconds);
                if (!string.IsNullOrWhiteSpace(fallback)) _nativeReaderFallbacks.Add(fallback);
            }
        }

        internal void RecordCache(long bytes, long limit)
        {
            lock (_gate)
            {
                if (_stopped != null) return;
                _cacheBytes = bytes;
                _cacheLimit = limit;
                _cachePeak = Math.Max(_cachePeak, bytes);
            }
        }

        internal void RecordGroupTargets(int count, int textureCount, int width, int height)
        {
            lock (_gate)
            {
                if (_stopped != null) return;
                _groupTargetCount = count;
                _groupTextureCount = textureCount;
                // Count allocated BGRA8 intermediate textures. This excludes
                // the final surface, readers, masks and any other GPU resources.
                _groupTargetBytes = (long)textureCount * width * height * 4;
                _peakGroupTargetBytes = Math.Max(_peakGroupTargetBytes, _groupTargetBytes);
            }
        }

        internal bool PresentationSurfacesRecorded
        {
            get { lock (_gate) return _presentationSurfaces != null; }
        }

        internal void RecordPresentationSurfaces(string[] surfaces)
        {
            lock (_gate) _presentationSurfaces ??= surfaces;
        }

        internal void RecordMonitorSurface(int width, int height, int quality, bool playing)
        {
            // Keep the published surface available to diagnostics after Pause ends the measurement.
            lock (_gate) _monitorSurface = (width, height, quality, playing);
        }

        internal void Present(double position, double sequenceFps, int quality, int targetFps, int width, int height,
            TimeSpan compositionWork, TimeSpan refreshElapsed, TimeSpan groupUpdate, TimeSpan presentationWait,
            TimeSpan? presentationQueue = null, TimeSpan? presentationServer = null, TimeSpan? presentationResume = null)
        {
            lock (_gate)
            {
                if (_stopped != null) return;
                var frame = (long)Math.Floor(position * Math.Max(1, sequenceFps) + 0.00001);
                if (frame == _lastFrameNumber) return;
                _lastFrameNumber = frame;
                var now = Elapsed();
                if (_lastFrame is { } last)
                {
                    var gap = now - last;
                    _maxGap = Math.Max(_maxGap, gap);
                    if (_frameIntervals.Count < 3600) _frameIntervals.Add(gap);
                }
                _firstFrame ??= now;
                _lastFrame = now;
                _frames++;
                _totalCompositionWorkMs += compositionWork.TotalMilliseconds;
                if (_compositionSamples.Count < 3600)
                {
                    _compositionSamples.Add(compositionWork.TotalMilliseconds);
                    _refreshSamples.Add(refreshElapsed.TotalMilliseconds);
                    _groupUpdateSamples.Add(groupUpdate.TotalMilliseconds);
                    _presentationWaitSamples.Add(presentationWait.TotalMilliseconds);
                    if (presentationQueue is { } queue) _presentationQueueSamples.Add(queue.TotalMilliseconds);
                    if (presentationServer is { } server) _presentationServerSamples.Add(server.TotalMilliseconds);
                    if (presentationResume is { } resume) _presentationResumeSamples.Add(resume.TotalMilliseconds);
                    _outsideGroupSamples.Add(Math.Max(0, (refreshElapsed - groupUpdate).TotalMilliseconds));
                }
                _quality = quality;
                _targetFps = targetFps;
                _position = position;
                if (width > 0 && height > 0)
                {
                    var resolution = $"{width}x{height}";
                    _compositionSizes[resolution] = _compositionSizes.GetValueOrDefault(resolution) + 1;
                    if (_lastSize != (width, height) && _resolutionChanges.Count < 64)
                        _resolutionChanges.Add(new { timeline_seconds = position, elapsed_ms = now, width, height });
                    _lastSize = (width, height);
                }
            }
        }

        internal void Stop()
        {
            lock (_gate) _stopped ??= Elapsed();
        }

        internal object Describe()
        {
            lock (_gate)
            {
                return new
                {
                    enabled = true, start_seconds = _start, last_composed_seconds = _position,
                    measured_ms = _stopped ?? Elapsed(), first_pcm_ms = _audio, first_composition_ms = _firstFrame,
                    composed_timeline_frames = _frames, quality_long_edge = _quality, requested_fps = _targetFps,
                    composition_fps = _frames > 1 && _lastFrame > _firstFrame
                        ? (_frames - 1) * 1000 / (_lastFrame - _firstFrame) : null,
                    p95_composition_gap_ms = Percentile95(_frameIntervals),
                    p95_composition_work_ms = Percentile95(_compositionSamples),
                    p95_monitor_refresh_ms = Percentile95(_refreshSamples),
                    p95_group_update_ms = Percentile95(_groupUpdateSamples),
                    p95_presentation_wait_ms = Percentile95(_presentationWaitSamples),
                    p95_presentation_queue_ms = Percentile95(_presentationQueueSamples),
                    p95_presentation_server_ms = Percentile95(_presentationServerSamples),
                    p95_presentation_resume_ms = Percentile95(_presentationResumeSamples),
                    presentation_surfaces = _presentationSurfaces,
                    p95_refresh_outside_group_ms = Percentile95(_outsideGroupSamples),
                    media_engine_samples = _mediaEngineSamples, media_engine_new_frames = _mediaEngineNewFrames,
                    p95_media_engine_frame_error_ms = Percentile95(_mediaEngineFrameErrors),
                    max_media_engine_frame_error_ms = _mediaEngineSamples > 0 ? (double?)_maxMediaEngineFrameError : null,
                    software_samples = _softwareSamples, software_new_frames = _softwareNewFrames,
                    p95_software_frame_error_ms = Percentile95(_softwareFrameErrors),
                    max_software_frame_error_ms = _softwareSamples > 0 ? (double?)_maxSoftwareFrameError : null,
                    native_reader_fallbacks = _nativeReaderFallbacks.ToArray(),
                    longest_composition_gap_ms = _maxGap, counts = new Dictionary<string, int>(_counts),
                    mean_composition_work_ms = _frames == 0 ? (double?)null : _totalCompositionWorkMs / _frames,
                    composition_sizes = new Dictionary<string, int>(_compositionSizes),
                    reader_sizes = new Dictionary<string, int>(_readerSizes),
                    preview_cache = new { bytes = _cacheBytes, limit_bytes = _cacheLimit, peak_bytes = _cachePeak },
                    group_targets = new { count = _groupTargetCount, texture_count = _groupTextureCount, bytes = _groupTargetBytes, peak_bytes = _peakGroupTargetBytes },
                    resolution_changes = _resolutionChanges.ToArray(),
                    last_monitor_surface = _monitorSurface is { } monitor
                        ? new { width = monitor.Width, height = monitor.Height, quality_index = monitor.Quality,
                            playing = monitor.Playing } : null,
                    last_failure = _lastFailure
                };
            }
        }

        private static double? Percentile95(List<double> samples) => samples.Count == 0 ? null :
            samples.OrderBy(value => value).ElementAt((int)Math.Ceiling(samples.Count * .95) - 1);

        private double Elapsed() => Stopwatch.GetElapsedTime(_started).TotalMilliseconds;
    }
}

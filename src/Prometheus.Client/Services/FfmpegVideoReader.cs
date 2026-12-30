using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Channels;

namespace Prometheus.Client.Services;

/// <summary>Decodes software video into bounded BGRA frames; the compositor still runs on D3D11.</summary>
internal sealed class FfmpegVideoReader : IDisposable
{
    private const int MovPipeBuffer = 512 * 1024;
    private readonly string _path;
    private readonly int _width;
    private readonly int _height;
    private readonly double _fps;
    private readonly bool _alpha;
    private readonly bool _timed;
    private readonly string? _decoder;
    private readonly bool _packedMovAlpha;
    private readonly bool _premultiplyPackedAlpha;
    private readonly bool _largeFramePipe;
    private bool _largeFramePipeRejected;
    private readonly bool _experimentalOpaquePlayback;
    private readonly int _playbackStride;
    private int _processStride;
    private bool _processPlaying;
    private bool _shortExactSeek;
    private Channel<double>? _timestamps;
    private double? _pendingTime;
    private bool _endOfStream;
    private readonly object _readLock = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _closing;
    private byte[] _frame;
    private byte[]? _nextFrame;
    private Process? _process;
    private NamedPipeServerStream? _framePipe;
    private double _nextTime;
    private double _frameTime = double.NaN;
    private int _disposed;

    public byte[] Frame => _frame;
    public long FrameVersion { get; private set; }
    internal double FrameTime => _frameTime;

    public FfmpegVideoReader(string path, int width, int height, double fps, bool alpha,
        bool timed, string? decoder = null, bool packedMovAlpha = false, bool sourcePremultiplied = false,
        bool? experimentalOpaquePlayback = null, bool highRateStallRecovery = false)
    {
        _path = path;
        _width = width;
        _height = height;
        _fps = fps > 0 ? fps : 30;
        _alpha = alpha;
        _timed = timed;
        _decoder = decoder;
        _packedMovAlpha = packedMovAlpha;
        _premultiplyPackedAlpha = packedMovAlpha && !sourcePremultiplied;
        // High-rate stall recovery benefits from the pipe even when the preview is downscaled.
        _largeFramePipe = OperatingSystem.IsWindows() && (_packedMovAlpha ||
            (highRateStallRecovery || (long)width * height >= 1920L * 1080) && Environment.GetEnvironmentVariable("PROMETHEUS_O1_RAW_PIPE") == "1");
        _experimentalOpaquePlayback = _timed && !_alpha &&
            ((long)width * height >= 1920L * 1080 || highRateStallRecovery &&
                Environment.GetEnvironmentVariable("PROMETHEUS_O1_PENDING_SEEK_RECOVERY") == "1") &&
            (experimentalOpaquePlayback ?? Environment.GetEnvironmentVariable("PROMETHEUS_O1_SOFTWARE_PLAYBACK") == "1");
        // Bound raw transfer for large ProRes frames while the timeline is moving.
        // Select before scale so skipped frames also skip the color conversion.
        _playbackStride = (packedMovAlpha && decoder == "prores") || _experimentalOpaquePlayback
            ? Math.Clamp((int)Math.Ceiling(width * (double)height * _fps / 150_000_000), 1, 8)
            : 1;
        _frame = GC.AllocateUninitializedArray<byte>(checked(width * height * 4));
        _closing = _lifetime.Token;
    }

    public Task<bool> ReadPreviewAtAsync(double seconds, bool playing, CancellationToken cancellation) =>
        Task.Run(() => ReadAt(seconds, cancellation, preview: true, playing: playing), cancellation);

    private bool ReadAt(double seconds, CancellationToken cancellation, bool preview, bool playing)
    {
        lock (_readLock)
        {
            cancellation.ThrowIfCancellationRequested();
            if (_closing.IsCancellationRequested) return false;
            seconds = Math.Max(0, seconds);
            if (!_timed && !double.IsNaN(_frameTime) && Math.Abs(_frameTime - seconds) < 0.45 / _fps)
                return true;

            var forceOriginalSeek = false;
            while (true)
            {
                try
                {
                    var stride = playing ? _playbackStride : 1;
                    // Draining a backlog of full-size frames keeps the monitor behind its clock.
                    var forwardWindow = _experimentalOpaquePlayback && preview && playing
                        ? Math.Max(stride > 1 ? .25 : .50, 3 * stride / _fps)
                        : stride > 1 ? .15 : 1;
                    var seek = _timed
                        ? seconds < _frameTime - 0.0001 || seconds > Math.Max(_pendingTime ?? _frameTime, _nextTime) + forwardWindow
                        : seconds < _nextTime - 1.5 / _fps || seconds > _nextTime + 0.5;
                    var restart = _process == null || seek || _processStride != stride ||
                        (_experimentalOpaquePlayback && preview && _processPlaying != playing);
                    if (restart) Restart(seconds, preview, playing, stride, forceOriginalSeek);

                    var process = _process!;
                    using var cancelRead = cancellation.UnsafeRegister(static state => Kill((Process)state!), process);
                    using var closeRead = _closing.UnsafeRegister(static state => Kill((Process)state!), process);
                    if (restart && _framePipe is { } pipe) ConnectFramePipe(pipe, process, cancellation);

                    var frameVersion = FrameVersion;
                    if (_timed)
                    {
                        if (!ReadTimedFrames(process, seconds, cancellation))
                        {
                            // A sparse or irregular source has no preceding frame in the short
                            // seek window. Decode from the earlier keyframe as before.
                            Stop();
                            forceOriginalSeek = true;
                            continue;
                        }
                    }
                    else
                    {
                        while (_nextTime <= seconds + 0.45 / _fps && ReadFrame(process, cancellation))
                        {
                            PublishFrame(_nextTime);
                            _nextTime += 1 / _fps;
                        }
                    }
                    if (_premultiplyPackedAlpha && FrameVersion != frameVersion) BgraAlpha.Premultiply(_frame);
                    cancellation.ThrowIfCancellationRequested();
                    return !_closing.IsCancellationRequested && !double.IsNaN(_frameTime);
                }
                catch (Exception error) when (_largeFramePipe && !_packedMovAlpha && !_largeFramePipeRejected &&
                    !cancellation.IsCancellationRequested && !_closing.IsCancellationRequested &&
                    (error is IOException or TimeoutException or UnauthorizedAccessException or InvalidOperationException or Win32Exception))
                {
                    // The existing stdout route is also suitable for devices or
                    // Windows policies that cannot create this larger named pipe.
                    _largeFramePipeRejected = true;
                    Stop();
                }
                catch
                {
                    Stop();
                    throw;
                }
                finally
                {
                    if (_closing.IsCancellationRequested || cancellation.IsCancellationRequested) Stop();
                }
            }
        }
    }

    public bool ReadAt(double seconds, CancellationToken cancellation = default) =>
        ReadAt(seconds, cancellation, preview: false, playing: false);

    private bool ReadTimedFrames(Process process, double seconds, CancellationToken cancellation)
    {
        // The timestamp belongs to the complete raw frame in the other pipe.
        while (true)
        {
            if (!_pendingTime.HasValue)
            {
                if (!ReadFrame(process, cancellation)) break;
                try
                {
                    _pendingTime = _timestamps!.Reader.ReadAsync(cancellation).AsTask().GetAwaiter().GetResult();
                }
                catch (ChannelClosedException) when (_closing.IsCancellationRequested) { return true; }
                catch (ChannelClosedException ex)
                {
                    throw new InvalidDataException("FFmpeg no entregó el tiempo del fotograma.", ex);
                }
            }

            if (_shortExactSeek && double.IsNaN(_frameTime) &&
                (double.IsNaN(_pendingTime.Value) || _pendingTime.Value > seconds + 0.0001)) return false;
            var time = double.IsNaN(_pendingTime.Value) ? _nextTime : _pendingTime.Value;
            _pendingTime = time;
            _nextTime = time + _processStride / _fps;
            if (!double.IsNaN(_frameTime) && time > seconds + 0.0001) break;
            PublishFrame(time);
            _pendingTime = null;
            if (time >= seconds - 0.0001) break;
        }
        return !_shortExactSeek || !double.IsNaN(_frameTime);
    }

    private bool ReadFrame(Process process, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (_endOfStream || _closing.IsCancellationRequested) return false;
        _nextFrame ??= GC.AllocateUninitializedArray<byte>(_frame.Length);
        var output = _framePipe ?? process.StandardOutput.BaseStream;
        try { output.ReadExactly(_nextFrame); }
        catch (EndOfStreamException)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!_closing.IsCancellationRequested && process.WaitForExit(100) && process.ExitCode != 0)
                throw new InvalidDataException("FFmpeg no pudo decodificar el vídeo.");
            _endOfStream = true;
            return false;
        }
        return true;
    }

    private void PublishFrame(double seconds)
    {
        (_frame, _nextFrame) = (_nextFrame!, _frame);
        _frameTime = seconds;
        FrameVersion++;
    }

    private void Restart(double seconds, bool preview, bool playing, int stride, bool forceOriginalSeek)
    {
        Stop();
        string? pipeName = null;
        if (_largeFramePipe && !_largeFramePipeRejected)
        {
            pipeName = "Prometheus-VideoFrame-" + Guid.NewGuid().ToString("N");
            _framePipe = new NamedPipeServerStream(pipeName, PipeDirection.In, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,
                MovPipeBuffer, 0);
        }
        var info = new ProcessStartInfo(LocalMediaService.Tool("ffmpeg"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = _framePipe == null,
            RedirectStandardError = true
        };
        void Add(params string[] args) { foreach (var arg in args) info.ArgumentList.Add(arg); }
        Add("-hide_banner", "-loglevel", _timed ? "info" : "error", "-nostats", "-noautorotate");
        var fastPlaybackSeek = _experimentalOpaquePlayback && preview && playing;
        _shortExactSeek = _experimentalOpaquePlayback && preview && !playing && !forceOriginalSeek;
        var seekSeconds = fastPlaybackSeek ? Math.Max(0, seconds - 1 / _fps) :
            _shortExactSeek ? Math.Max(0, seconds - 2 / _fps) : seconds;
        if (_timed)
        {
            Add("-copyts", "-start_at_zero");
            // During preview catch-up, let FFmpeg decode/discard pre-seek frames
            // internally instead of transferring the entire GOP as BGRA.
            if (!fastPlaybackSeek && !_shortExactSeek) Add("-noaccurate_seek");
        }
        if (_decoder != null) Add("-c:v", _decoder);
        if (_packedMovAlpha && _decoder == "prores")
            Add("-threads:v", Math.Clamp(Environment.ProcessorCount, 1, 4).ToString(CultureInfo.InvariantCulture),
                "-thread_type", "slice");
        if (preview) Add("-filter_threads", Math.Clamp(Environment.ProcessorCount, 1, 4).ToString(CultureInfo.InvariantCulture));
        var selection = stride == 1 ? "" : $"select=not(mod(n\\,{stride})),";
        Add("-ss", seekSeconds.ToString("0.########", CultureInfo.InvariantCulture), "-i", _path,
            "-map", "0:V:0", "-an", "-sn", "-dn", "-vf",
            selection + $"scale={_width}:{_height}:flags=fast_bilinear" +
            (_alpha && !_packedMovAlpha ? ",format=rgba,premultiply=inplace=1,format=bgra" : ",format=bgra") +
            (_timed ? ",settb=1/1000000,showinfo=checksum=0" : ""),
            "-fps_mode", "passthrough", "-f", "rawvideo", "-pix_fmt", "bgra");
        if (preview || _packedMovAlpha) Add("-threads:v", "1");
        if (pipeName == null) Add("pipe:1");
        else Add("-y", @"file:\\.\pipe\" + pipeName);
        _process = Process.Start(info) ?? throw new InvalidOperationException("No se pudo abrir el vídeo con alfa.");
        _timestamps = _timed ? Channel.CreateUnbounded<double>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = true }) : null;
        _ = DrainDiagnosticsAsync(_process.StandardError, _timestamps?.Writer);
        _pendingTime = null;
        _processStride = stride;
        _processPlaying = playing;
        _endOfStream = false;
        _frameTime = double.NaN;
        _nextTime = seekSeconds;
    }

    private void ConnectFramePipe(NamedPipeServerStream pipe, Process process, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation, _closing);
        deadline.CancelAfter(TimeSpan.FromSeconds(6));
        try
        {
            var connected = pipe.WaitForConnectionAsync(deadline.Token);
            var exited = process.WaitForExitAsync(deadline.Token);
            Task.WhenAny(connected, exited).GetAwaiter().GetResult();
            if (!pipe.IsConnected && exited.IsCompletedSuccessfully)
                throw new InvalidDataException("FFmpeg terminó antes de abrir el canal de vídeo.");
            connected.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested && !_closing.IsCancellationRequested)
        {
            throw new TimeoutException("FFmpeg no abrió el canal de vídeo a tiempo.");
        }
        finally { deadline.Cancel(); }
    }

    private static async Task DrainDiagnosticsAsync(StreamReader errors, ChannelWriter<double>? timestamps)
    {
        try
        {
            while (await errors.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (timestamps != null && TryReadFrameTimestamp(line, out var time))
                    timestamps.TryWrite(time);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        finally { timestamps?.TryComplete(); }
    }

    internal static bool TryReadFrameTimestamp(string line, out double seconds)
    {
        seconds = double.NaN;
        if (!line.StartsWith("[Parsed_showinfo_", StringComparison.Ordinal) ||
            !line.Contains(" n:", StringComparison.Ordinal)) return false;
        const string key = " pts:";
        var start = line.IndexOf(key, StringComparison.Ordinal);
        if (start >= 0)
        {
            var value = line[(start + key.Length)..].TrimStart();
            var end = value.IndexOf(' ');
            if (long.TryParse(end < 0 ? value : value[..end], NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var microseconds))
                seconds = microseconds / 1_000_000d;
        }
        // Preserve one timestamp entry per raw frame even if the source has no PTS.
        return true;
    }

    private static void Kill(Process process)
    {
        // Package-manager shims can leave the actual FFmpeg process alive.
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) when (process.HasExited) { }
        catch (Win32Exception) when (process.HasExited) { }
    }

    private void Stop()
    {
        if (_process != null)
        {
            // On Windows Kill can return before FFmpeg closes its source and pipes.
            // Wait for FFmpeg to close its source and pipes before retrying or disposing.
            var process = _process;
            _process = null;
            try
            {
                Kill(process);
                process.WaitForExit();
            }
            finally { process.Dispose(); }
        }
        _framePipe?.Dispose();
        _framePipe = null;
    }

    internal void ResetForReuse()
    {
        lock (_readLock)
        {
            Stop();
            _pendingTime = null;
            _frameTime = double.NaN;
            _nextTime = 0;
            _endOfStream = false;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _lifetime.Cancel();
        lock (_readLock) Stop();
        _lifetime.Dispose();
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Prometheus.Client.Services;

internal sealed class YouTubeRequestQueue
{
    internal static YouTubeRequestQueue Shared { get; } = new(statePath:
        Path.Combine(Prometheus.Common.Persistence.PortablePaths.DataDirectory, "youtube-wait.json"));
    private sealed record SavedWait(DateTimeOffset Until, bool Verification);
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
    private readonly Queue<DateTimeOffset> _attempts = new();
    private readonly int _attemptsPerMinute;
    private readonly string? _statePath;
    private readonly object _stateLock = new();
    private readonly SemaphoreSlim _serial = new(1, 1);
    private readonly Func<DateTimeOffset> _now;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private DateTimeOffset _afterRequest;
    private DateTimeOffset _limitedUntil;
    private int _rateLimits;
    private TaskCompletionSource? _verification;

    internal YouTubeRequestQueue(Func<DateTimeOffset>? now = null, Func<TimeSpan, CancellationToken, Task>? delay = null,
        string? statePath = null, int attemptsPerMinute = 12)
    {
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _delay = delay ?? Task.Delay;
        _statePath = statePath;
        _attemptsPerMinute = Math.Max(1, attemptsPerMinute);
        if (statePath == null || !File.Exists(statePath)) return;
        try
        {
            if (JsonSerializer.Deserialize<SavedWait>(File.ReadAllText(statePath)) is { } state)
            {
                _limitedUntil = state.Until;
                if (state.Verification)
                    _verification = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("No se pudo leer la espera guardada de descargas.", error);
        }
    }

    internal void ResumeAfterVerification()
    {
        lock (_stateLock)
        {
            if (_verification == null) return;
            SaveWait(verification: false);
            Interlocked.Exchange(ref _verification, null)?.TrySetResult();
        }
    }

    private void SaveWait(bool verification)
    {
        if (_statePath == null) return;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_statePath))!);
        var temporary = _statePath + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(new SavedWait(_limitedUntil, verification)));
        File.Move(temporary, _statePath, overwrite: true);
    }

    internal async Task<T> RunAsync<T>(Func<Task<T>> request, CancellationToken token,
        Action<TimeSpan, bool>? waiting = null, Action? verificationWait = null)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _verification) is { } verification)
            {
                if (verificationWait == null) throw new WebDownloadFailure(WebFailureKind.Verification);
                verificationWait();
                await verification.Task.WaitAsync(token);
                continue;
            }

            await _serial.WaitAsync(token);
            try
            {
                if (Volatile.Read(ref _verification) != null) continue;
                var now = _now();
                while (_attempts.TryPeek(out var oldest) && now - oldest >= Window) _attempts.Dequeue();
                var due = _limitedUntil > _afterRequest ? _limitedUntil : _afterRequest;
                // yt-dlp exposes operations here. An operation can make several HTTP requests.
                if (_attempts.Count >= _attemptsPerMinute && _attempts.Peek() + Window > due)
                    due = _attempts.Peek() + Window;
                var wait = due - now;
                if (wait > TimeSpan.Zero)
                {
                    waiting?.Invoke(wait, _limitedUntil > _now());
                    while (wait > TimeSpan.Zero)
                    {
                        await _delay(wait > TimeSpan.FromHours(1) ? TimeSpan.FromHours(1) : wait, token);
                        wait = due - _now();
                    }
                }
                token.ThrowIfCancellationRequested();
                while (_attempts.TryPeek(out var spent) && _now() - spent >= Window) _attempts.Dequeue();
                _attempts.Enqueue(_now());
                try
                {
                    var result = await request();
                    _rateLimits = 0;
                    return result;
                }
                catch (WebDownloadFailure error)
                {
                    lock (_stateLock)
                    {
                        var previous = _limitedUntil;
                        if (error.Kind == WebFailureKind.RateLimit)
                        {
                            _rateLimits = Math.Min(_rateLimits + 1, 5);
                            var next = _now().AddSeconds(Math.Min(600, 60 * (1 << (_rateLimits - 1))));
                            _limitedUntil = error.RetryAfter is { } server && server > next ? server : next;
                        }
                        if (error.Kind == WebFailureKind.Network && error.RetryAfter is { } retry && retry > _limitedUntil)
                            _limitedUntil = retry;
                        if (error.Kind == WebFailureKind.Verification)
                            Volatile.Write(ref _verification, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
                        if (_limitedUntil != previous || error.Kind == WebFailureKind.Verification)
                            SaveWait(_verification != null);
                    }
                    throw;
                }
                finally { _afterRequest = _now().AddSeconds(1); }
            }
            finally { _serial.Release(); }
        }
    }
}

using System;
using System.Threading;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia.Controls;
using Prometheus.Client.Views;
using Prometheus.Core.Model;

namespace Prometheus.Client.Services;

// One reservation shared by the monitor, transcript panel and MCP. The owner and
// reservation are managed on the UI thread. Workers report progress independently.
internal sealed class HeavyAnalysisWork(Window owner, PlaybackTransport transport)
{
    internal const string BusyMessage = "Hay un análisis en curso. Espera a que termine o cancélalo antes de continuar.";
    internal Session? Active { get; private set; }
    internal event Action? Changed;
    private readonly List<Job> _recent = new();
    private readonly Dictionary<string, Auxiliary> _auxiliary = new();
    internal IReadOnlyList<Job> Recent => _recent;
    internal IEnumerable<Auxiliary> AuxiliaryJobs => _auxiliary.Values;
    internal sealed record Job(string Id, string Title, string? ClipId, string State, ProgressState Progress,
        string? Error, string? AssetId = null, object? Result = null);

    internal Auxiliary Track(string title, Action cancel, string? clipId = null, string? assetId = null)
    {
        var job = new Auxiliary(this, title, cancel, clipId, assetId);
        _auxiliary.Add(job.Status.Id, job);
        return job;
    }

    private void Save(Job job)
    {
        _recent.Insert(0, job);
        if (_recent.Count > 40) _recent.RemoveAt(40);
    }

    internal sealed class Auxiliary(HeavyAnalysisWork owner, string title, Action cancel, string? clipId, string? assetId) : IDisposable
    {
        internal Job Status { get; private set; } = new(Guid.NewGuid().ToString("N"), title, clipId, "running",
            new("preparing", title), null, assetId);

        internal void Report(string stage, string message, double? fraction = null)
        {
            if (Status.State == "running") Status = Status with { Progress = new(stage, message, fraction) };
        }

        internal void Cancel()
        {
            if (Status.State != "running") return;
            Status = Status with { State = "cancelling" };
            cancel();
        }

        internal void Complete(object result) => Status = Status with { State = "completed", Result = result };
        internal void Fail(Exception error) => Status = Status with { State = "failed", Error = error.Message };
        internal void Cancelled() => Status = Status with { State = "cancelled" };

        public void Dispose()
        {
            owner._auxiliary.Remove(Status.Id);
            if (Status.State == "running") Status = Status with { State = "ended" };
            if (Status.State == "cancelling") Cancelled();
            owner.Save(Status);
        }
    }

    internal void EnsureIdle(Session? permitted = null)
    {
        if (Active != null && Active != permitted) throw new InvalidOperationException(BusyMessage);
    }

    internal Session Begin(string title, Clip clip, string initialStage, bool showDialog = true)
    {
        EnsureIdle();
        var session = new Session(this, title, clip.Id, initialStage);
        Active = session;
        try
        {
            Changed?.Invoke();
            if (showDialog)
            {
                transport.Pause();
                session.Show(owner, title, clip);
            }
            return session;
        }
        catch
        {
            session.DisposeSource();
            Active = null;
            Changed?.Invoke();
            throw;
        }
    }

    internal sealed record ProgressState(string Stage, string Message, double? Fraction = null);

    internal sealed class Session(HeavyAnalysisWork work, string title, string clipId, string initialMessage) : IAsyncDisposable,
        IProgress<double>, IProgress<(int Done, int Total)>
    {
        private readonly CancellationTokenSource _source = new();
        private ProgressState _progress = new("preparing", initialMessage);
        private AnalysisProgressDialog? _dialog;
        private Task? _dialogClosed;
        private Task? _cancelling;
        private Task _preparation = Task.CompletedTask;

        internal void DeferStartUntil(Task release) => _preparation = Task.WhenAll(_preparation, release);
        internal Task WaitForPreparationAsync() => _preparation.WaitAsync(Token);

        internal string Id { get; } = Guid.NewGuid().ToString("N");
        private string? _error;
        private bool _completed;
        internal void Complete() => _completed = true;
        internal void Fail(Exception error) => _error = error.Message;
        internal Job Snapshot(string state) => new(Id, title, clipId, state, Progress, _error);

        internal CancellationToken Token => _source.Token;
        internal bool IsCancelling => _source.IsCancellationRequested;
        internal ProgressState Progress => Volatile.Read(ref _progress);

        internal void Show(Window owner, string title, Clip clip)
        {
            _dialog = new AnalysisProgressDialog(title, clip, this);
            _dialogClosed = _dialog.ShowDialog(owner);
        }

        internal void Cancel()
        {
            if (_cancelling != null) return;
            // A worker may be blocked in I/O. Run its process-stop callbacks off
            // the UI thread so the user immediately sees the cancellation state.
            _cancelling = _source.CancelAsync();
            _dialog?.RefreshProgress();
        }

        internal void Report(string stage, string message, double? fraction = null) =>
            Volatile.Write(ref _progress, new(stage, message, fraction));

        void IProgress<double>.Report(double value)
        {
            if (value <= 0.08) Report("loading_model", "Cargando el modelo Whisper…");
            else Report("transcribing", "Transcribiendo el audio…", Math.Max(Progress.Fraction ?? 0, value));
        }

        void IProgress<(int Done, int Total)>.Report((int Done, int Total) value)
        {
            if (value.Total > 0)
                Report("tracking", $"Procesando fotogramas · {value.Done:N0} de {value.Total:N0}",
                    (double)value.Done / value.Total);
        }

        internal void DisposeSource() => _source.Dispose();

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (_cancelling != null) await _cancelling;
            }
            finally
            {
                try
                {
                    _dialog?.Finish();
                    if (_dialogClosed != null) await _dialogClosed;
                }
                finally
                {
                    work.Save(Snapshot(IsCancelling ? "cancelled" : _completed ? "completed" :
                        _error != null ? "failed" : "ended"));
                    DisposeSource();
                    work.Active = null;
                    work.Changed?.Invoke();
                }
            }
        }
    }
}

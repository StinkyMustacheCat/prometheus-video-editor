using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Prometheus.Core.Model;
using Prometheus.Core.Storage;

namespace Prometheus.Client.Services;

internal sealed record PrerenderBar(PrerenderSpan Span, bool Ready, ExportMediaWarning[] BlockingWarnings);

internal sealed class PrerenderController
{
    private readonly ProjectController _controller;
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Background);
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private PrerenderIdleDelay _idle = new();
    private (string Project, string? Sequence, long Version, string? Path) _view;
    private CancellationTokenSource? _refresh;
    private CancellationTokenSource? _render;
    private Task? _cancelling;
    private Task _work = Task.CompletedTask;
    private bool _automaticRun;
    private bool _automaticSettled;
    private bool _hasPendingBars;
    private bool _manualStarting;
    private bool _manualCancelRequested;
    private bool _foregroundBusy;
    private bool _pointerDown;
    private bool _closed;

    internal PrerenderSettings Settings { get; private set; } = PrerenderSettings.Load();
    internal IReadOnlyList<PrerenderBar> Bars { get; private set; } = [];
    internal sealed record Job(string Id, string ProjectId, string? SequenceId, bool Automatic, string State,
        int Completed = 0, int Blocked = 0, string? Error = null, double? ReadyThrough = null, int? Total = null);
    private readonly List<Job> _recentJobs = new();
    internal Job? LastJob { get; private set; }
    internal Job? FindJob(string id) => LastJob?.Id == id ? LastJob : _recentJobs.FirstOrDefault(job => job.Id == id);
    internal bool Busy => _render != null;
    internal bool ManualEditLocked => _manualStarting || Busy && !_automaticRun;
    internal bool CanStartManual => Settings.Enabled && !_manualStarting && (!Busy || _automaticRun);
    internal event Action? Changed;

    private TimeSpan IdleBaseline => TimeSpan.FromSeconds(Settings.IdleSeconds);
    private (string Project, string? Sequence, long Version, string? Path) CurrentView =>
        (_controller.CurrentProject.Id, _controller.CurrentProject.ActiveSequenceId,
            _controller.StateVersion, _controller.ResourceProjectPath);

    internal PrerenderController(ProjectController controller)
    {
        _controller = controller;
        _view = CurrentView;
        _timer.Tick += (_, _) => CheckIdle();
        WatchInput(controller.OwnerWindow);
        controller.StateChanged += OnProjectChanged;
        controller.Transport.PlayingChanged += _ => OnForegroundChanged();
        controller.Transport.Seeked += NoteActivity;
        controller.ExportQueue.Changed += OnForegroundChanged;
        controller.AnalysisWork.Changed += OnForegroundChanged;
    }

    private void OnProjectChanged()
    {
        var current = CurrentView;
        if (_view == current) return;
        var sameSequence = _view.Project == current.Project && _view.Sequence == current.Sequence;
        var edit = sameSequence && _view.Version != current.Version;
        _view = current;
        if (!sameSequence) _idle = new();
        _idle.RecordActivity(_clock.Elapsed, IdleBaseline, edit);
        _automaticSettled = false;
        CancelCurrent();
        Refresh();
    }

    internal void Apply(PrerenderSettings settings)
    {
        settings.Save();
        Settings = settings;
        _idle = new();
        _idle.RecordActivity(_clock.Elapsed, IdleBaseline, edited: false);
        _automaticSettled = false;
        CancelCurrent();
        Refresh();
    }

    private void OnForegroundChanged()
    {
        var busy = _controller.Transport.IsPlaying || _controller.ExportQueue.IsRendering ||
            _controller.AnalysisWork.Active != null;
        if (_foregroundBusy == busy) return;
        _foregroundBusy = busy;
        if (busy)
        {
            if (_automaticRun && _controller.Transport.IsPlaying && !_controller.ExportQueue.IsRendering &&
                _controller.AnalysisWork.Active == null)
                _controller.ReportStatus("Prerender en reposo · en pausa durante la reproducción");
            CancelCurrent();
        }
        NoteActivity();
    }

    private void NoteActivity()
    {
        if (_closed || !Settings.Enabled || !Settings.Automatic) return;
        _idle.RecordActivity(_clock.Elapsed, IdleBaseline, edited: false);
        if (_automaticRun) CancelCurrent();
        ArmAutomatic();
    }

    internal void WatchInput(Window window)
    {
        window.AddHandler(InputElement.KeyDownEvent, (_, _) => NoteActivity(), RoutingStrategies.Tunnel, true);
        window.AddHandler(InputElement.TextInputEvent, (_, _) => NoteActivity(), RoutingStrategies.Tunnel, true);
        window.AddHandler(InputElement.PointerPressedEvent, (_, _) =>
        {
            _pointerDown = true;
            NoteActivity();
        }, RoutingStrategies.Tunnel, true);
        window.AddHandler(InputElement.PointerReleasedEvent, (_, _) =>
        {
            _pointerDown = false;
            NoteActivity();
        }, RoutingStrategies.Tunnel, true);
        window.AddHandler(InputElement.PointerMovedEvent, (_, _) =>
        {
            if (_pointerDown) NoteActivity();
        }, RoutingStrategies.Tunnel, true);
        window.AddHandler(InputElement.PointerCaptureLostEvent, (_, _) => ReleasePointer(),
            RoutingStrategies.Direct | RoutingStrategies.Bubble, true);
        window.AddHandler(InputElement.PointerWheelChangedEvent, (_, _) => NoteActivity(), RoutingStrategies.Tunnel, true);
        window.Deactivated += (_, _) => ReleasePointer();
        window.Activated += (_, _) => ArmAutomatic();
    }

    private void ReleasePointer()
    {
        if (!_pointerDown) return;
        _pointerDown = false;
        NoteActivity();
    }

    private bool CanSchedule => !_closed && Settings.Enabled && Settings.Automatic && !Settings.PausedForStorage && !_automaticSettled &&
        !_foregroundBusy && !_pointerDown && !Busy && !_manualStarting && _refresh == null && _hasPendingBars;

    private void ArmAutomatic()
    {
        if (!CanSchedule)
        {
            _timer.Stop();
            return;
        }
        if (_timer.IsEnabled) return;
        var remaining = _idle.Remaining(_clock.Elapsed, IdleBaseline);
        _timer.Interval = remaining > TimeSpan.Zero ? remaining : TimeSpan.FromMilliseconds(1);
        _timer.Start();
    }

    private void CheckIdle()
    {
        _timer.Stop();
        if (!CanSchedule) return;
        if (_idle.Remaining(_clock.Elapsed, IdleBaseline) > TimeSpan.Zero)
        {
            ArmAutomatic();
            return;
        }
        Start(automatic: true, heavyOnly: true, []);
    }

    internal async void Refresh(bool clear = true)
    {
        if (_closed) return;
        _timer.Stop();
        _refresh?.Cancel();
        if (clear)
        {
            Bars = [];
            _hasPendingBars = false;
            Changed?.Invoke();
        }
        if (!Settings.Enabled || _controller.CurrentProject.ActiveSequence?.DurationSeconds is not > 0) return;
        using var work = new CancellationTokenSource();
        _refresh = work;
        try
        {
            await Task.Delay(120, work.Token);
            var project = ProjectStore.Clone(_controller.CurrentProject);
            var path = _controller.ResourceProjectPath;
            var settings = Settings;
            var bars = await Task.Run(() => InspectBars(project, path, settings, work.Token), work.Token);
            if (work.IsCancellationRequested) return;
            Bars = bars;
            _hasPendingBars = bars.Any(bar => bar.Span.Heavy && !bar.Ready);
            Changed?.Invoke();
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (!work.IsCancellationRequested) _controller.ReportStatus("Prerender: " + error.Message);
        }
        finally
        {
            if (_refresh == work)
            {
                _refresh = null;
                ArmAutomatic();
            }
        }
    }

    internal static PrerenderBar[] InspectBars(Project project, string? path, PrerenderSettings settings, CancellationToken token)
    {
        var design = project.ActiveSequence!;
        var options = settings.Options(design);
        var output = ExportPresentation.OutputSequence(design, options);
        var media = new ExportMediaPlan(project, path, 0, design.DurationSeconds, false, token, planAudio: false);
        return PrerenderPlan.Build(project, path, media, output, options, 0, design.DurationSeconds)
            .Where(span => span.HasPicture)
            .Select(span => new PrerenderBar(span, PrerenderCache.Find(span, options.Format) != null,
                BlockingWarnings(span, media).ToArray())).ToArray();
    }

    private static IEnumerable<ExportMediaWarning> BlockingWarnings(PrerenderSpan span, ExportMediaPlan media) =>
        media.Warnings.Where(warning => warning.Kind == "video" &&
            warning.StartSeconds < span.End && warning.EndSeconds > span.Start &&
            (span.VisibleClipIds == null || span.VisibleClipIds.Contains(warning.ClipId)));

    internal async Task<string?> StartManualAsync(bool heavyOnly, string[] selected, string scope = "editor")
    {
        if (_closed) return null;
        if (!Settings.Enabled) { _controller.ReportStatus("El prerender está desactivado."); return null; }
        if (!CanStartManual) { _controller.ReportStatus("Ya hay un prerender manual en curso."); return null; }
        if (_controller.ExportQueue.IsRendering || _controller.AnalysisWork.Active != null)
        { _controller.ReportStatus("Espera a que termine la exportación o el análisis para prerenderizar."); return null; }
        if (_controller.CurrentProject.ActiveSequence?.DurationSeconds is not > 0)
        { _controller.ReportStatus("El montaje está vacío."); return null; }
        _manualStarting = true;
        _manualCancelRequested = false;
        var view = CurrentView;
        var settings = Settings;
        try
        {
            if (_controller.OwnerWindow.IsVisible)
                _ = new Prometheus.Client.Views.PrerenderProgressDialog(this).ShowDialog(_controller.OwnerWindow);
            _controller.Transport.Pause();
            CancelCurrent();
            await _work;
            if (!_closed && !_manualCancelRequested && CurrentView == view && Settings == settings &&
                !_foregroundBusy && !_controller.Transport.IsPlaying)
                return Start(automatic: false, heavyOnly, selected, scope);
            return null;
        }
        finally
        {
            _manualStarting = false;
            Changed?.Invoke();
            ArmAutomatic();
        }
    }

    private string? Start(bool automatic, bool heavyOnly, string[] selected, string scope = "editor")
    {
        if (_controller.CurrentProject.ActiveSequence?.DurationSeconds is not > 0) return null;
        var project = ProjectStore.Clone(_controller.CurrentProject);
        _timer.Stop();
        _render = new CancellationTokenSource();
        _automaticRun = automatic;
        LastJob = new(Guid.NewGuid().ToString("N"), project.Id, project.ActiveSequenceId, automatic, "running");
        _controller.ReportStatus(automatic ? $"Prerender en reposo · preparando {Settings.FormatLabel}…" :
            $"Preparando prerender {Settings.FormatLabel}…");
        Changed?.Invoke();
        _work = RunAsync(project, _controller.ResourceProjectPath, Settings, automatic, heavyOnly, selected, scope, _render);
        return LastJob.Id;
    }

    private async Task RunAsync(Project project, string? path, PrerenderSettings settings, bool automatic,
        bool heavyOnly, string[] selected, string scope, CancellationTokenSource source)
    {
        var prefix = automatic ? "Prerender en reposo" : "Prerender manual";
        try
        {
            IProgress<PrerenderSpan> progress = new Progress<PrerenderSpan>(span =>
            {
                if (source.IsCancellationRequested || _render != source) return;
                LastJob = LastJob! with { Completed = LastJob!.Completed + 1, ReadyThrough = span.End };
                Bars = Bars.Select(bar => bar.Span.Key == span.Key ? bar with { Ready = true } : bar).ToArray();
                Changed?.Invoke();
                _controller.ReportStatus($"{prefix} · {(span.Heavy ? "rojos" : "amarillos")} · listo hasta " +
                    ExportMediaPlan.Timecode(span.End));
            });
            var count = await Task.Run(async () =>
            {
                var design = project.ActiveSequence!;
                var options = settings.Options(design);
                var (inspection, media) = SequenceExportService.Prepare(project, path, null,
                    options with { AllowOffline = true }, source.Token, planAudio: false);
                if (!inspection.Ready) throw new InvalidOperationException(string.Join(Environment.NewLine, inspection.Issues));
                var output = ExportPresentation.OutputSequence(design, options);
                var spans = PrerenderPlan.Build(project, path, media!, output, options, 0, design.DurationSeconds);
                var ranges = automatic || scope == "all" ? [] : SelectedRanges(design, selected, scope);
                var requested = PrerenderPlan.Prioritize(spans.Where(span => span.HasPicture && (!heavyOnly || span.Heavy) &&
                    (ranges.Length == 0 || ranges.Any(range => span.Start < range.End && span.End > range.Start)) &&
                    PrerenderCache.Find(span, options.Format) == null)).ToArray();
                var available = requested.Where(span => !BlockingWarnings(span, media!).Any()).ToArray();
                Dispatcher.UIThread.Post(() =>
                {
                    if (_render != source || source.IsCancellationRequested) return;
                    LastJob = LastJob! with { Total = available.Length, Blocked = requested.Length - available.Length };
                    Changed?.Invoke();
                });
                if (available.Length == 0 && requested.Length > 0)
                    return (Done: 0, Missing: requested.Length, HasPicture: true);

                if (available.Length > 0)
                {
                    var heavyKeys = spans.Where(span => span.HasPicture && span.Heavy).Select(span => span.Key);
                    await SequenceExportService.PrerenderAsync(project, path, output, media!, available, heavyKeys,
                        options, settings.DiskMiB * 1024L * 1024, progress.Report, source.Token);
                }
                return (Done: available.Length, Missing: requested.Length - available.Length,
                    HasPicture: spans.Any(span => span.HasPicture && (ranges.Length == 0 ||
                        ranges.Any(range => span.Start < range.End && span.End > range.Start))));
            }, source.Token);

            source.Token.ThrowIfCancellationRequested();
            if (automatic) _automaticSettled = true;
            LastJob = LastJob! with { State = count.Missing > 0 && count.Done == 0 ? "blocked" : "completed",
                Completed = count.Done, Total = count.Done, Blocked = count.Missing };
            _controller.ReportStatus(count.Missing > 0 && count.Done == 0
                ? "Los tramos pendientes requieren medios originales o finales conectados."
                : count.Done > 0
                ? $"{prefix} terminado · {count.Done} tramo(s)" +
                    (count.Missing > 0 ? $" · {count.Missing} pendiente(s) por medios" : "")
                : !count.HasPicture ? "El rango no tiene imagen para prerenderizar."
                : heavyOnly ? "El rango no tiene tramos rojos pendientes." : "El rango ya está prerenderizado.");
        }
        catch (OperationCanceledException)
        {
            LastJob = LastJob! with { State = "cancelled" };
            if (!_closed && !_foregroundBusy)
                _controller.ReportStatus(automatic ? "Prerender en reposo · en pausa" : "Prerender manual detenido.");
        }
        catch (Exception error)
        {
            LastJob = LastJob! with { State = source.IsCancellationRequested ? "cancelled" : "failed", Error = error.Message };
            if (!source.IsCancellationRequested)
            {
                if (automatic) _automaticSettled = true;
                _controller.ReportStatus($"{prefix}: {error.Message}");
            }
        }
        finally
        {
            if (_cancelling != null)
            {
                try { await _cancelling; }
                catch (AggregateException) { }
            }
            _recentJobs.Insert(0, LastJob!);
            if (_recentJobs.Count > 24) _recentJobs.RemoveAt(24);
            _cancelling = null;
            _render = null;
            _automaticRun = false;
            source.Dispose();
            Changed?.Invoke();
            if (_refresh == null) Refresh(clear: false);
        }
    }

    private static (double Start, double End)[] SelectedRanges(Sequence design, string[] selected, string scope) =>
        scope != "selection" && design.MarkInSeconds is { } start && design.MarkOutSeconds is { } end && end > start
            ? [(start, end)]
            : design.Clips.Where(clip => selected.Contains(clip.Id))
                .Select(clip => (clip.TimelineStart.Seconds, clip.EndSeconds)).ToArray();

    private void CancelCurrent()
    {
        if (_render != null && _cancelling == null) _cancelling = _render.CancelAsync();
    }

    internal void Stop()
    {
        // An explicit stop also suppresses the automatic retry until the next edit or settings change.
        _manualCancelRequested = _manualStarting;
        _automaticSettled = true;
        CancelCurrent();
        ArmAutomatic();
    }

    internal void SetStoragePause(bool paused) => Apply(Settings with { PausedForStorage = paused });

    internal async Task PauseForExportAsync()
    {
        CancelCurrent();
        await _work;
    }

    internal async Task CloseAsync()
    {
        _closed = true;
        _timer.Stop();
        _refresh?.Cancel();
        await PauseForExportAsync();
    }
}

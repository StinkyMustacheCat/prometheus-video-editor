using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Prometheus.Core.Model;
using Prometheus.Core.Storage;

namespace Prometheus.Client.Services;

internal sealed record PrerenderBar(PrerenderSpan Span, bool Ready);

internal sealed class PrerenderController
{
    private readonly ProjectController _controller;
    private CancellationTokenSource? _refresh;
    private CancellationTokenSource? _render;
    private Task _work = Task.CompletedTask;
    private bool _closed;
    internal PrerenderSettings Settings { get; private set; } = PrerenderSettings.Load();
    internal IReadOnlyList<PrerenderBar> Bars { get; private set; } = [];
    internal bool Busy => _render != null;
    internal event Action? Changed;

    internal PrerenderController(ProjectController controller)
    {
        _controller = controller;
        controller.StateChanged += OnProjectChanged;
        controller.Transport.PlayingChanged += playing => { if (playing) Cancel(); };
    }

    private void OnProjectChanged()
    {
        Cancel();
        Refresh();
    }

    internal void Apply(PrerenderSettings settings)
    {
        settings.Save();
        Settings = settings;
        OnProjectChanged();
    }

    internal async void Refresh()
    {
        if (_closed) return;
        _refresh?.Cancel();
        // Hide stale results while a new revision is being evaluated.
        Bars = [];
        Changed?.Invoke();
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
            Changed?.Invoke();
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (!work.IsCancellationRequested) _controller.ReportStatus("Prerender: " + error.Message);
        }
        finally
        {
            if (_refresh == work) _refresh = null;
        }
    }

    private static PrerenderBar[] InspectBars(Project project, string? path, PrerenderSettings settings, CancellationToken token)
    {
        var design = project.ActiveSequence!;
        var options = settings.Options(design);
        var output = ExportPresentation.OutputSequence(design, options);
        var media = new ExportMediaPlan(project, path, 0, design.DurationSeconds, false, token, planAudio: false);
        return PrerenderPlan.Build(project, path, media, output, options, 0, design.DurationSeconds)
            .Where(span => span.HasPicture)
            .Select(span => new PrerenderBar(span, H264PrerenderCache.Find(span) != null)).ToArray();
    }

    internal void Start(bool heavyOnly, IReadOnlyCollection<string> selected)
    {
        if (!Settings.Enabled) { _controller.ReportStatus("El prerender manual está desactivado."); return; }
        if (Busy) { _controller.ReportStatus("Ya hay un prerender en curso."); return; }
        if (_controller.ExportQueue.IsRendering || _controller.AnalysisWork.Active != null)
        { _controller.ReportStatus("Espera a que termine la exportación o el análisis para prerenderizar."); return; }
        var project = ProjectStore.Clone(_controller.CurrentProject);
        if (project.ActiveSequence?.DurationSeconds is not > 0) return;
        var path = _controller.ResourceProjectPath;
        _controller.Transport.Pause();
        _render = new CancellationTokenSource();
        _controller.ReportStatus("Preparando prerender H.264…");
        Changed?.Invoke();
        _work = RunAsync(project, path, Settings, heavyOnly, selected.ToArray(), _render);
    }

    private async Task RunAsync(Project project, string? path, PrerenderSettings settings, bool heavyOnly,
        string[] selected, CancellationTokenSource source)
    {
        try
        {
            var progress = new Progress<PrerenderSpan>(span =>
            {
                if (source.IsCancellationRequested) return;
                Bars = Bars.Select(bar => bar.Span.Key == span.Key ? bar with { Ready = true } : bar).ToArray();
                Changed?.Invoke();
                _controller.ReportStatus("Prerender H.264 · listo hasta " + ExportMediaPlan.Timecode(span.End));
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
                var scope = design.MarkInSeconds is { } start && design.MarkOutSeconds is { } end && end > start
                    ? new[] { (Start: start, End: end) }
                    : design.Clips.Where(clip => selected.Contains(clip.Id))
                        .Select(clip => (Start: clip.TimelineStart.Seconds, End: clip.EndSeconds)).ToArray();
                var requested = spans.Where(span => span.HasPicture && (!heavyOnly || span.Heavy) &&
                    (scope.Length == 0 || scope.Any(range => span.Start < range.End && span.End > range.Start)) &&
                    H264PrerenderCache.Find(span) == null).OrderByDescending(span => span.Heavy).ToArray();
                var available = requested.Where(span => !media!.Warnings.Any(w => w.Kind == "video" &&
                    w.StartSeconds < span.End && w.EndSeconds > span.Start)).ToArray();
                if (available.Length == 0 && requested.Length > 0)
                    throw new InvalidOperationException("Los tramos pendientes requieren medios originales o finales conectados.");
                await SequenceExportService.PrerenderH264Async(project, path, output, media!, available, options,
                    settings.DiskMiB * 1024L * 1024, span => ((IProgress<PrerenderSpan>)progress).Report(span), source.Token);
                return (Done: available.Length, Missing: requested.Length - available.Length);
            }, source.Token);
            _controller.ReportStatus(count.Done > 0
                ? $"Prerender H.264 terminado · {count.Done} tramo(s)" +
                    (count.Missing > 0 ? $" · {count.Missing} pendiente(s) por medios" : "")
                : heavyOnly ? "El rango no tiene tramos rojos pendientes." : "El rango ya está prerenderizado.");
        }
        catch (OperationCanceledException) { _controller.ReportStatus("Prerender detenido."); }
        catch (Exception error) { _controller.ReportStatus("Prerender: " + error.Message); }
        finally
        {
            _render = null;
            source.Dispose();
            Refresh();
        }
    }

    internal void Cancel()
    {
        if (_render is { IsCancellationRequested: false } operation) _ = operation.CancelAsync();
    }

    internal async Task PauseForExportAsync()
    {
        Cancel();
        await _work;
    }

    internal async Task CloseAsync()
    {
        _closed = true;
        _refresh?.Cancel();
        await PauseForExportAsync();
    }
}

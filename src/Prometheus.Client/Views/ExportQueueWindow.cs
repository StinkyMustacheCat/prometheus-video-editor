using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Prometheus.Client.Services;

namespace Prometheus.Client.Views;

internal sealed class ExportQueueWindow : Window
{
    private readonly ExportQueueService _queue;
    private readonly ListBox _jobs;
    private readonly TextBlock _info;
    private readonly TextBlock _message;
    private readonly Button _run;
    private readonly Button _retry;
    private readonly Button _cancel;
    private readonly Button _remove;
    private readonly Button _open;
    private readonly Dictionary<string, (TextBlock Name, TextBlock Detail)> _rows = new();
    private IReadOnlyList<ExportQueueJob>? _shownJobs;

    internal ExportQueueWindow(ExportQueueService queue)
    {
        _queue = queue;
        Title = "Cola de exportación";
        Width = 690;
        Height = 440;
        MinWidth = 560;
        MinHeight = 310;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _jobs = new ListBox
        {
            ItemTemplate = new FuncDataTemplate<ExportQueueJob>((job, _) => MakeRow(job!), supportsRecycling: false)
        };
        _jobs.SelectionChanged += (_, _) => RefreshSelection();
        _message = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightSalmon };
        _info = new TextBlock { TextWrapping = TextWrapping.Wrap, MinHeight = 38 };
        _run = Button("Iniciar pendientes", () => _queue.StartPrepared(), accent: true);
        _retry = Button("Reintentar", () => _queue.Retry(Selected().Id));
        _cancel = Button("Cancelar trabajo", () => _queue.Cancel(Selected().Id));
        _remove = Button("Quitar de la cola", () => _queue.Remove(Selected().Id));
        _open = Button("Abrir carpeta", OpenOutput);
        var actions = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var button in new[] { _cancel, _retry, _remove, _open, _run })
        {
            button.Margin = new Thickness(0, 0, 6, 6);
            actions.Children.Add(button);
        }

        var heading = new TextBlock { FontSize = 17, FontWeight = FontWeight.SemiBold, Text = "Trabajos de exportación" };
        var footer = new StackPanel { Spacing = 7, Children = { _info, _message, actions } };
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), Margin = new Thickness(16) };
        grid.Children.Add(heading);
        Grid.SetRow(_jobs, 1);
        _jobs.Margin = new Thickness(0, 10);
        grid.Children.Add(_jobs);
        Grid.SetRow(footer, 2);
        grid.Children.Add(footer);
        Content = grid;
        _queue.Changed += Refresh;
        Closed += (_, _) => _queue.Changed -= Refresh;
        Refresh();
    }

    private Button Button(string caption, Action action, bool accent = false)
    {
        var button = new Button { Content = caption, Classes = { accent ? "nle-accent" : "nle-btn" } };
        button.Click += (_, _) =>
        {
            _message.Text = "";
            try { action(); }
            catch (Exception error) { _message.Text = error.Message; }
        };
        return button;
    }

    private ExportQueueJob Selected() => _jobs.SelectedItem is ExportQueueJob job
        ? _queue.Find(job.Id) : throw new InvalidOperationException("Selecciona un trabajo.");

    private void OpenOutput()
    {
        var folder = Path.GetDirectoryName(Selected().OutputPath)!;
        if (!Directory.Exists(folder)) throw new DirectoryNotFoundException("La carpeta de destino todavía no existe.");
        Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
    }

    private Control MakeRow(ExportQueueJob job)
    {
        var name = new TextBlock { FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        var detail = new TextBlock { FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis };
        _rows[job.Id] = (name, detail);
        UpdateRow(job, name, detail);
        return new StackPanel { Margin = new Thickness(4), Spacing = 3, Children = { name, detail } };
    }

    private void UpdateRow(ExportQueueJob job, TextBlock name, TextBlock detail)
    {
        var state = job.State switch
        {
            "prepared" => "Preparado", "queued" => "En espera",
            "running" => $"Exportando · {_queue.Progress(job):P0}",
            "cancelling" => "Cancelando", "completed" => "Terminado", "failed" => "Error",
            "cancelled" => "Cancelado", "interrupted" => "Interrumpido", _ => job.State
        };
        name.Text = Path.GetFileName(job.OutputPath) + " · " + state;
        var format = SequenceExportService.Extension(job.Options.Format).TrimStart('.').ToUpperInvariant();
        detail.Text = $"{job.ProjectName} / {job.SequenceName} · revisión {job.Revision} · {format} · " +
            $"{ExportMediaPlan.Timecode(job.Inspection.StartSeconds)}–{ExportMediaPlan.Timecode(job.Inspection.EndSeconds)}";
    }

    private void Refresh()
    {
        if (!ReferenceEquals(_shownJobs, _queue.Jobs))
        {
            var previous = (_jobs.SelectedItem as ExportQueueJob)?.Id;
            _rows.Clear();
            _shownJobs = _queue.Jobs;
            _jobs.ItemsSource = _shownJobs;
            _jobs.SelectedItem = _shownJobs.FirstOrDefault(job => job.Id == previous) ?? _shownJobs.FirstOrDefault();
        }
        foreach (var job in _queue.Jobs)
            if (_rows.TryGetValue(job.Id, out var row)) UpdateRow(job, row.Name, row.Detail);
        RefreshSelection();
    }

    private void RefreshSelection()
    {
        if (_run == null) return;
        var available = _queue.AvailabilityError == null;
        var job = _jobs.SelectedItem as ExportQueueJob;
        _run.IsEnabled = available && _queue.Jobs.Any(x => x.State is "prepared" or "queued");
        _retry.IsEnabled = available && job?.State is "failed" or "interrupted" or "cancelled";
        _cancel.IsEnabled = available && job?.State is "prepared" or "queued" or "running";
        _remove.IsEnabled = available && job != null && job.State is not ("running" or "cancelling");
        _open.IsEnabled = job?.State == "completed";
        _info.Text = _queue.AvailabilityError ?? (job == null
            ? "Añade trabajos desde el diálogo Exportar montaje."
            : job.OutputPath + (job.Error == null ? "" : Environment.NewLine + job.Error));
    }
}

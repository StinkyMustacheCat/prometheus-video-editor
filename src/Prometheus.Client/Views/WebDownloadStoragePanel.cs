using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Prometheus.Client.Services;

namespace Prometheus.Client.Views;

internal sealed class WebDownloadStoragePanel : UserControl
{
    private readonly ProjectController _controller;
    private readonly WebDownloadStorage _downloads;
    private readonly StackPanel _rows = new() { Spacing = 8 };
    private readonly TextBlock _state = Label();
    private readonly TextBlock _selection = Label();
    private readonly Button _refresh = new() { Content = "Actualizar descargas" };
    private readonly Button _release = new() { Content = "Liberar seleccionadas", Classes = { "nle-accent" } };
    private readonly Button _restore = new() { Content = "Volver a descargar" };
    private readonly Button _verify = new() { Content = "Verificar antiguas" };
    private readonly Button _cancel = new() { Content = "Detener", IsVisible = false };
    private readonly HashSet<string> _toRelease = new();
    private readonly HashSet<string> _toRestore = new();
    private readonly HashSet<string> _toVerify = new();
    private readonly DispatcherTimer _progress = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private WebDownloadStorage.Review? _review;
    private CancellationTokenSource? _scan;
    private string? _lastJob;

    internal WebDownloadStoragePanel(ProjectController controller)
    {
        _controller = controller;
        _downloads = controller.WebDownloads;
        foreach (var button in new[] { _refresh, _verify, _restore, _release, _cancel })
            button.Margin = new Thickness(0, 0, 8, 0);
        var buttons = new WrapPanel { Orientation = Orientation.Horizontal,
            Children = { _refresh, _verify, _restore, _release, _cancel } };
        var panel = new DockPanel { Margin = new Thickness(8), LastChildFill = true };
        var header = new StackPanel { Spacing = 7, Children = { Label("Selecciona archivos descargados para liberar espacio o recuperarlos."), _selection, buttons, _state } };
        DockPanel.SetDock(header, Dock.Top);
        panel.Children.Add(header);
        panel.Children.Add(new ScrollViewer { Content = _rows, Margin = new Thickness(0, 8, 0, 0) });
        Content = panel;
        _refresh.Click += async (_, _) => await RefreshAsync();
        _release.Click += async (_, _) => await RunAsync("release", _toRelease);
        _restore.Click += async (_, _) => await RunAsync("restore", _toRestore);
        _verify.Click += async (_, _) => await RunAsync("verify", _toVerify);
        _cancel.Click += (_, _) => { if (_downloads.Current is { } job) _downloads.Cancel(job.Id); };
        _progress.Tick += async (_, _) => await ObserveAsync();
        AttachedToVisualTree += async (_, _) =>
        {
            _progress.Start();
            await RefreshAsync();
        };
        DetachedFromVisualTree += (_, _) => { _progress.Stop(); _scan?.Cancel(); };
        UpdateControls();
    }

    private async Task ObserveAsync()
    {
        if (_downloads.Current is not { } job) return;
        if (_downloads.Running)
        {
            var task = job.Kind switch
            {
                "release" => "Liberando descargas",
                "verify" => "Verificando descargas",
                _ => "Recuperando descargas"
            };
            _state.Text = task +
                $" · {job.Results.Length} de {job.Total}";
            UpdateControls();
        }
        else if (_lastJob != job.Id && _scan == null)
        {
            _lastJob = job.Id;
            await RefreshAsync(Summary(job));
        }
    }

    private async Task RefreshAsync(string? message = null)
    {
        if (_scan != null || _downloads.Running) return;
        using var scan = new CancellationTokenSource();
        _scan = scan;
        _review = null;
        _toRelease.Clear();
        _toRestore.Clear();
        _toVerify.Clear();
        _rows.Children.Clear();
        _state.Text = "Revisando descargas…";
        UpdateControls();
        try
        {
            var review = await _downloads.ReviewAsync(scan.Token);
            if (scan.IsCancellationRequested) return;
            _review = review;
            foreach (var item in review.Items) AddRow(item);
            var eligible = review.Items.Where(item => item.State == "eligible").ToArray();
            _state.Text = message ?? (review.Path == null ? "Guarda el proyecto para revisar sus descargas." :
                review.Items.Length == 0 ? "El proyecto aún no tiene descargas web." :
                $"{eligible.Length} archivo(s) elegibles · {Size(eligible.Sum(item => item.Bytes))}.");
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { _state.Text = error.Message; }
        finally { _scan = null; UpdateControls(); }
    }

    private void AddRow(WebDownloadStorage.Item item)
    {
        var status = item.State switch
        {
            "eligible" => "Disponible para liberar",
            "released" => "Liberada · se puede volver a descargar",
            "unverified" => "Descarga antigua · comprueba el original remoto antes de liberar",
            _ => item.Reason ?? "Protegida"
        };
        var title = $"{item.Name} · {(item.Role == "preview" ? "ligera" : "completa")} · {Size(item.Bytes)}";
        var row = new StackPanel { Spacing = 3 };
        if (item.State is "eligible" or "released" or "unverified")
        {
            var ids = item.State switch { "eligible" => _toRelease, "unverified" => _toVerify, _ => _toRestore };
            var tick = new CheckBox { Content = Label(title) };
            tick.IsCheckedChanged += (_, _) =>
            {
                if (tick.IsChecked == true) ids.Add(item.Id);
                else ids.Remove(item.Id);
                UpdateControls();
            };
            row.Children.Add(tick);
        }
        else row.Children.Add(Label(title));
        row.Children.Add(Label(status));
        row.Children.Add(new TextBlock { Text = item.Path, TextWrapping = TextWrapping.Wrap, Opacity = .67 });
        _rows.Children.Add(new Border { Padding = new Thickness(8), BorderThickness = new Thickness(0, 0, 0, 1),
            BorderBrush = Brushes.DimGray, Child = row });
    }

    private void UpdateControls()
    {
        var ready = _scan == null && !_downloads.Running;
        _rows.IsEnabled = ready;
        _refresh.IsEnabled = ready;
        _release.IsEnabled = ready && _review != null && _toRelease.Count > 0;
        _restore.IsEnabled = ready && _review != null && _toRestore.Count > 0;
        _verify.IsEnabled = ready && _review != null && _toVerify.Count > 0;
        _cancel.IsVisible = _downloads.Running;
        var bytes = _review?.Items.Where(item => _toRelease.Contains(item.Id)).Sum(item => item.Bytes) ?? 0;
        _selection.Text = $"{_toRelease.Count} para liberar · {Size(bytes)}    {_toRestore.Count} para recuperar";
    }

    private async Task RunAsync(string operation, HashSet<string> selection)
    {
        if (_review is not { } review || _downloads.Running) return;
        var ids = selection.ToHashSet();
        if (ids.Count == 0) return;
        if (operation == "release" && !await ConfirmAsync(ids.Count, review.Items.Where(item => ids.Contains(item.Id)).Sum(item => item.Bytes)))
            return;
        try
        {
            var run = operation switch
            {
                "release" => _downloads.StartRelease(review, ids),
                "verify" => _downloads.StartVerify(review, ids),
                _ => _downloads.StartRestore(review, ids)
            };
            UpdateControls();
            await run.Completion;
            _lastJob = run.Job.Id;
            await RefreshAsync(Summary(_downloads.GetJob(run.Job.Id)));
        }
        catch (Exception error) { await RefreshAsync(error.Message); }
    }

    private async Task<bool> ConfirmAsync(int count, long bytes)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return false;
        var confirm = new Button { Content = "Liberar espacio", Classes = { "nle-accent" } };
        var cancel = new Button { Content = "Cancelar" };
        var window = new Window { Title = "Confirmar liberación", Width = 465, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var message = Label($"Se revisarán {count} descarga(s) para liberar hasta {Size(bytes)}. " +
            "Se conservarán los enlaces, los clips y sus recortes." +
            (_controller.IsDirty ? " Se guardará el proyecto antes de liberar." : ""));
        confirm.Click += (_, _) => window.Close(true);
        cancel.Click += (_, _) => window.Close(false);
        window.Content = new StackPanel { Margin = new Thickness(14), Spacing = 10, Children = { message,
            new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                Spacing = 8, Children = { cancel, confirm } } } };
        return await window.ShowDialog<bool>(owner);
    }

    private static string Summary(WebDownloadStorage.Job job)
    {
        if (job.Error != null) return job.Error;
        var done = job.Results.Count(result => result.State is "released" or "restored" or "verified");
        var detail = job.Results.FirstOrDefault(result => result.Error != null)?.Error;
        var summary = job.Kind switch
        {
            "release" => $"{done} liberada(s) · {Size(job.Results.Sum(result => result.RemovedBytes))}.",
            "verify" => $"{done} verificada(s). Puedes incluirlas en la próxima selección.",
            _ => $"{done} recuperada(s)."
        };
        return (job.State == "cancelled" ? "Operación detenida. " : "") + summary +
            (detail == null ? "" : " " + detail);
    }

    private static TextBlock Label(string text = "") => new() { Text = text, TextWrapping = TextWrapping.Wrap };
    private static string Size(long bytes) => bytes < 1024 ? $"{bytes:N0} B" :
        bytes < 1024L * 1024 ? $"{bytes / 1024.0:N1} KiB" : $"{bytes / (1024.0 * 1024):N1} MiB";
}

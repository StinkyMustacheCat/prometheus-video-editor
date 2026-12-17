using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Prometheus.Client.Services;
using Prometheus.Core.Storage;

namespace Prometheus.Client.Views;

internal sealed class StorageCleanupDialog : Window
{
    private static readonly (StorageCategory Category, string Name, string? Effect)[] Categories =
    [
        (StorageCategory.Project, "Archivo .pthproj", null),
        (StorageCategory.Media, "Medios dentro del proyecto", null),
        (StorageCategory.LinkedMedia, "Medios y recursos enlazados fuera del proyecto", null),
        (StorageCategory.Resources, "Recursos del proyecto", null),
        (StorageCategory.OtherAssets, "Otros archivos en .assets", null),
        (StorageCategory.Recovery, "Recuperación y copias de trabajos", null),
        (StorageCategory.Export, "Exportaciones de la cola", null),
        (StorageCategory.CurrentPrerender, "Prerender reutilizable del proyecto", "Los tramos eliminados tendrán que procesarse de nuevo."),
        (StorageCategory.SharedPrerender, "Prerender de otros montajes o ajustes", "Otros proyectos podrían tener que prerenderizar de nuevo."),
        (StorageCategory.AlphaProxy, "Proxies de previsualización", "Incluye para limpieza solo proxies cuyo original está conectado al proyecto."),
        (StorageCategory.Waveform, "Formas de onda", "Se recalculan al volver a consultar el audio."),
        (StorageCategory.Thumbnail, "Miniaturas", "Se vuelven a generar al abrir la bandeja de medios."),
        (StorageCategory.Temporary, "Temporales abandonados", "Archivos reconocidos con más de dos días y sin uso durante la limpieza.")
    ];

    private sealed record ScanVersion(string Project, string? Path, long Revision, PrerenderSettings Settings);
    private readonly ProjectController _controller;
    private readonly StorageRoots _roots = StorageRoots.Current;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly HashSet<StorageCategory> _selection = [StorageCategory.Waveform, StorageCategory.Thumbnail, StorageCategory.Temporary];
    private readonly TextBlock _heading = new() { FontSize = 18, FontWeight = FontWeight.SemiBold };
    private readonly TextBlock _total = Label();
    private readonly TextBlock _space = Label();
    private readonly TextBlock _status = Label();
    private readonly TextBlock _estimate = Label();
    private readonly TextBlock _paths = Label();
    private readonly StackPanel _overview = new() { Spacing = 8 };
    private readonly StackPanel _checks = new() { Spacing = 8 };
    private readonly Button _refresh = ButtonFor("Actualizar análisis");
    private readonly Button _clean = ButtonFor("Limpiar caché regenerable", accent: true);
    private readonly Button _resume = ButtonFor("Reanudar prerender automático");
    private readonly CheckBox _pause = new() { Content = "Pausar prerender automático después de limpiar", IsChecked = true };
    private StorageInventory? _inventory;
    private ScanVersion? _version;
    private bool _busy;
    private bool _cleaning;

    internal StorageCleanupDialog(ProjectController controller, bool showWebDownloads = false)
    {
        _controller = controller;
        Title = "Almacenamiento y limpieza";
        Width = 750;
        Height = 680;
        MinWidth = 590;
        MinHeight = 490;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var details = new Expander { Header = "Ver rutas seleccionadas",
            Content = new ScrollViewer { Content = _paths, MaxHeight = 170 } };
        var tabs = new TabControl { Items =
        {
            new TabItem { Header = "Resumen", Content = new ScrollViewer { Content = Panel(_space, _overview) } },
            new TabItem { Header = "Limpiar caché", Content = new ScrollViewer { Content = Panel(_checks, _pause, details) } },
            new TabItem { Header = "Descargas web", Content = new WebDownloadStoragePanel(controller) }
        } };
        if (showWebDownloads) tabs.SelectedIndex = 2;
        var close = ButtonFor("Cerrar");
        close.Click += (_, _) => Close();
        _refresh.Click += async (_, _) => await RefreshAsync();
        _clean.Click += async (_, _) => await CleanAsync();
        _resume.Click += (_, _) =>
        {
            try
            {
                _controller.Prerender.SetStoragePause(false);
                _status.Text = "Prerender automático reanudado.";
                UpdateButtons();
            }
            catch (Exception error) { _status.Text = error.Message; }
        };
        var toolbar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Right, Children = { _refresh, close, _clean } };
        var footer = Panel(_status, _estimate, _resume, toolbar);
        var layout = new Grid { Margin = new Thickness(14), RowDefinitions = new("Auto,*,Auto") };
        Grid.SetRow(tabs, 1);
        Grid.SetRow(footer, 2);
        layout.Children.Add(Panel(_heading, _total));
        layout.Children.Add(tabs);
        layout.Children.Add(footer);
        Content = layout;
        Opened += async (_, _) => await RefreshAsync();
        Closing += (_, e) => { if (_cleaning) e.Cancel = true; };
        Closed += (_, _) => { _lifetime.Cancel(); _lifetime.Dispose(); };
        UpdateButtons();
    }

    private ScanVersion Version() => new(_controller.CurrentProject.Id, _controller.ResourceProjectPath,
        _controller.StateVersion, _controller.Prerender.Settings);

    private async Task RefreshAsync(string? report = null)
    {
        if (_busy) return;
        _busy = true;
        _inventory = null;
        _overview.Children.Clear();
        _checks.Children.Clear();
        _status.Text = "Analizando almacenamiento…";
        UpdateButtons();
        var token = _lifetime.Token;
        try
        {
            var version = Version();
            var project = ProjectStore.Clone(_controller.CurrentProject);
            var savedPath = _controller.CurrentProjectPath;
            _heading.Text = project.Name;
            var exports = _controller.ExportQueue.Jobs.Where(job => job.ProjectId == project.Id).Select(job => job.OutputPath).ToArray();
            var jobs = _controller.ExportQueue.SnapshotFiles(project.Id);
            var inventory = await Task.Run(() =>
            {
                var recovery = new ProjectRecoveryStore().List(savedPath, includeActive: true)
                    .Where(entry => entry.ProjectId == project.Id || savedPath != null && entry.OriginalPath == savedPath)
                    .Select(entry => entry.FilePath).ToArray();
                return StorageInventory.Scan(project, version.Path, version.Settings, exports, jobs, recovery, _roots, token);
            }, token);
            if (token.IsCancellationRequested) return;
            _inventory = inventory;
            _version = version;
            Populate(inventory, savedPath != null);
            _status.Text = (report ?? (Version() == version ? "Análisis actualizado." : "El proyecto cambió. Actualiza el análisis.")) +
                (inventory.Skipped == 0 ? "" : $" Se omitieron {inventory.Skipped} rutas o comprobaciones.") +
                (inventory.HasPrerenderClassification ? "" : " No se pudo clasificar todo el prerender de este proyecto.");
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (!token.IsCancellationRequested) _status.Text = "No se completó el análisis. " + error.Message; }
        finally { _busy = false; if (!token.IsCancellationRequested) UpdateButtons(); }
    }

    private void Populate(StorageInventory inventory, bool saved)
    {
        var local = inventory.Entries.Where(item => item.Category is StorageCategory.Project or
            StorageCategory.Media or StorageCategory.Resources or StorageCategory.OtherAssets).Sum(item => item.Bytes);
        var linked = inventory.Entries.Where(item => item.Category == StorageCategory.LinkedMedia).Sum(item => item.Bytes);
        _total.Text = (saved ? $"Proyecto en disco · {Size(local)}" : "Proyecto sin guardar") +
            $"     Enlaces externos · {Size(linked)}";
        _space.Text = "Espacio libre · " + (inventory.FreeSpace.Count == 0 ? "No disponible" :
            string.Join("   |   ", inventory.FreeSpace.OrderBy(pair => pair.Key).Select(pair => $"{pair.Key} {Size(pair.Value)}")));
        foreach (var (category, name, effect) in Categories)
        {
            var entries = inventory.Entries.Where(item => item.Category == category).ToArray();
            var line = Label($"{name} · {Size(entries.Sum(item => item.Bytes))}");
            var locations = entries.Select(item => item.Root).Distinct(StringComparer.OrdinalIgnoreCase).Take(8).ToArray();
            if (locations.Length > 0) ToolTip.SetTip(line, string.Join(Environment.NewLine, locations));
            _overview.Children.Add(line);
            if (effect == null) continue;
            var candidates = entries.Where(item => item.Removable).ToArray();
            var check = new CheckBox { Content = Label($"{name} · {Size(candidates.Sum(item => item.Bytes))} recuperables"),
                IsEnabled = candidates.Length > 0, IsChecked = candidates.Length > 0 && _selection.Contains(category) };
            ToolTip.SetTip(check, effect);
            check.IsCheckedChanged += (_, _) =>
            {
                if (check.IsChecked == true) _selection.Add(category);
                else _selection.Remove(category);
                UpdateButtons();
            };
            _checks.Children.Add(check);
        }
    }

    private StorageEntry[] Selected() =>
        _inventory?.Entries.Where(item => item.Removable && _selection.Contains(item.Category)).ToArray() ?? [];

    private void UpdateButtons()
    {
        var selected = Selected();
        var units = selected.GroupBy(item => Path.GetPathRoot(item.Path))
            .Select(group => $"{group.Key} {Size(group.Sum(item => item.Bytes))}");
        _estimate.Text = selected.Length == 0 ? "Sin archivos seleccionados para limpiar." :
            "Estimación · " + string.Join("   |   ", units) + $" · {selected.Length} archivo(s)";
        _paths.Text = string.Join(Environment.NewLine, selected.OrderByDescending(item => item.Bytes).Take(40)
            .Select(item => $"{Size(item.Bytes)}  {item.Path}")) +
            (selected.Length > 40 ? $"{Environment.NewLine}… y {selected.Length - 40} archivos más." : "");
        _checks.IsEnabled = _refresh.IsEnabled = !_busy;
        _clean.IsEnabled = !_busy && selected.Length > 0;
        _pause.IsEnabled = !_busy && selected.Any(item => item.Category == StorageCategory.CurrentPrerender);
        _resume.IsVisible = _controller.Prerender.Settings.PausedForStorage;
        _resume.IsEnabled = !_busy;
    }

    private async Task CleanAsync()
    {
        if (_busy || _inventory == null || Selected().Length == 0) return;
        var inventory = _inventory;
        var selected = Selected();
        var prerender = selected.Any(item => item.Category is StorageCategory.CurrentPrerender or StorageCategory.SharedPrerender);
        if (Version() == _version && !await ConfirmAsync(selected, prerender)) return;
        if (Version() != _version)
        {
            await RefreshAsync("El proyecto cambió. Revisa la selección y confirma de nuevo.");
            return;
        }
        var pause = _pause.IsEnabled && _pause.IsChecked == true;
        var selection = _selection.ToHashSet();
        _busy = _cleaning = true;
        _status.Text = "Limpiando archivos seleccionados…";
        UpdateButtons();
        var maintenance = false;
        string report;
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        void ProjectChanged() { if (Version() != _version) operation.Cancel(); }
        try
        {
            _controller.AnalysisWork.EnsureIdle();
            _controller.ExportQueue.BeginStorageMaintenance();
            maintenance = true;
            _controller.Transport.Pause();
            await _controller.Prerender.PauseForExportAsync();
            if (Version() != _version) throw new InvalidOperationException("El proyecto cambió. Revisa el análisis actualizado.");
            _controller.StateChanged += ProjectChanged;
            var result = await Task.Run(() => inventory.Clean(selection, _roots.Prerender, operation.Token), operation.Token);
            if (pause && result.RemovedCurrentPrerender) _controller.Prerender.SetStoragePause(true);
            var observed = string.Join("   |   ", result.FreeDelta.OrderBy(item => item.Key)
                .Select(item => $"{item.Key} {(item.Value >= 0 ? "+" : "−")}{Size(Math.Abs(item.Value))}"));
            report = $"{result.Deleted} eliminado(s) · {Size(result.RemovedBytes)} de archivos · {result.Skipped} omitido(s)." +
                (observed.Length == 0 ? "" : $" Variación libre medida · {observed}.");
        }
        catch (OperationCanceledException) { report = "La limpieza se detuvo porque cambió el proyecto."; }
        catch (Exception error) { report = error.Message; }
        finally
        {
            _controller.StateChanged -= ProjectChanged;
            if (maintenance) _controller.ExportQueue.EndStorageMaintenance();
            if (prerender) _controller.Prerender.Refresh();
            _busy = _cleaning = false;
        }
        await RefreshAsync(report);
    }

    private async Task<bool> ConfirmAsync(StorageEntry[] selected, bool prerender)
    {
        var dialog = new Window { Title = "Confirmar limpieza", Width = 475, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var cancel = ButtonFor("Cancelar");
        var apply = ButtonFor("Eliminar caché", accent: true);
        cancel.Click += (_, _) => dialog.Close(false);
        apply.Click += (_, _) => dialog.Close(true);
        dialog.Content = Panel(Label($"Eliminar {selected.Length} archivo(s) de caché. Espacio estimado: {Size(selected.Sum(item => item.Bytes))}."),
            Label(prerender ? "Los tramos seleccionados tendrán que volver a procesarse." :
                "Los archivos activos, bloqueados o modificados se omitirán."),
            new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right,
                Children = { cancel, apply } });
        return await dialog.ShowDialog<bool>(this);
    }

    private static StackPanel Panel(params Control[] controls)
    {
        var panel = new StackPanel { Margin = new Thickness(7), Spacing = 8 };
        foreach (var control in controls) panel.Children.Add(control);
        return panel;
    }

    private static Button ButtonFor(string content, bool accent = false) =>
        new() { Content = content, Classes = { accent ? "nle-accent" : "nle-btn" } };
    private static TextBlock Label(string text = "") => new() { Text = text, TextWrapping = TextWrapping.Wrap };
    private static string Size(long bytes) => bytes < 1024 ? $"{bytes:N0} B" :
        bytes < 1024 * 1024 ? $"{bytes / 1024.0:N1} KiB" :
        bytes < 1024L * 1024 * 1024 ? $"{bytes / (1024.0 * 1024):N1} MiB" : $"{bytes / (1024.0 * 1024 * 1024):N2} GiB";
}

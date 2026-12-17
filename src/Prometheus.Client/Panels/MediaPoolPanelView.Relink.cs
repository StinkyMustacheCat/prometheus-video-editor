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
using Avalonia.Platform.Storage;
using Prometheus.Client.Services;
using Prometheus.Core.Model;
using Prometheus.Core.Storage;

namespace Prometheus.Client.Panels;

public partial class MediaPoolPanelView
{
    private async Task RelinkAsync(Asset asset)
    {
        var controller = _controller;
        if (controller == null || TopLevel.GetTopLevel(this) is not Window owner) return;
        var project = controller.CurrentProject;
        var projectPath = controller.ResourceProjectPath;
        var oldPath = ProjectMediaRecovery.RecordedPath(asset, projectPath);
        var connected = File.Exists(oldPath);
        try
        {
            var path = await ChooseRelinkFileAsync(owner, asset.Name);
            if (path == null || !RelinkTargetCurrent(controller, project, projectPath)) return;
            var chosen = await FolderMediaRelink.PickAsync(project, new(asset, oldPath), path);
            if (!RelinkTargetCurrent(controller, project, projectPath)) return;
            if (connected)
            {
                ApplyRelink(controller, project, projectPath, [chosen]);
                return;
            }
            var remaining = FolderMediaRelink.Missing(project, projectPath)
                .Where(item => item.Asset.Id != asset.Id).ToArray();
            var roots = oldPath == null || remaining.Length == 0 ? null : FolderMediaRelink.FromAnchor(oldPath, path);
            var approved = await ReviewRelinkAsync(owner, project, [chosen], roots, remaining);
            if (approved != null) ApplyRelink(controller, project, projectPath, approved);
        }
        catch (Exception error) { controller.ReportStatus("No se pudo reconectar: " + error.Message); }
    }

    private async Task ReconnectFolderAsync()
    {
        AttachController();
        var controller = _controller;
        if (controller == null || TopLevel.GetTopLevel(this) is not Window owner) return;
        var project = controller.CurrentProject;
        var projectPath = controller.ResourceProjectPath;
        var missing = FolderMediaRelink.Missing(project, projectPath);
        if (missing.Length == 0)
        {
            controller.ReportStatus("El proyecto no tiene archivos pendientes de reconectar.");
            return;
        }

        try
        {
            var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Reconectar medios de una carpeta", AllowMultiple = false
            });
            if (folders.Count == 0 || !RelinkTargetCurrent(controller, project, projectPath)) return;
            var roots = FolderMediaRelink.ForFolder(missing, folders[0].Path.LocalPath);
            controller.ReportStatus("Buscando medios en la carpeta seleccionada…");
            var proposed = await FolderMediaRelink.SearchAsync(project, missing, roots);
            if (!RelinkTargetCurrent(controller, project, projectPath)) return;
            var approved = await ReviewRelinkAsync(owner, project, proposed);
            if (approved != null) ApplyRelink(controller, project, projectPath, approved);
        }
        catch (Exception error) { controller.ReportStatus("No se pudo revisar la carpeta: " + error.Message); }
    }

    private static bool RelinkTargetCurrent(ProjectController controller, Project project, string? path) =>
        controller.CurrentProject.Id == project.Id && controller.CurrentProject.Revision == project.Revision &&
        string.Equals(controller.ResourceProjectPath, path, StringComparison.OrdinalIgnoreCase);

    private static void ApplyRelink(ProjectController controller, Project project, string? path,
        FolderMediaRelink.Item[] approved)
    {
        if (!RelinkTargetCurrent(controller, project, path))
            throw new InvalidOperationException("El proyecto cambió. Vuelve a revisar los medios.");
        controller.Transport.Pause();
        var count = 0;
        controller.UndoRedo.Commit(candidate => count = FolderMediaRelink.Apply(candidate, path, approved),
            approved.Length == 1 ? "Reconectar " + approved[0].Asset.Name : "Reconectar carpeta de medios");
        controller.ReportStatus($"Medios reconectados: {count} · Ctrl+Z para deshacer");
    }

    private static async Task<string?> ChooseRelinkFileAsync(Window owner, string assetName)
    {
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        { Title = "Localizar " + assetName, AllowMultiple = false });
        return files.Count == 0 ? null : files[0].Path.LocalPath;
    }

    private static async Task<string?> ChooseCandidateAsync(Window owner, FolderMediaRelink.Item item)
    {
        if (item.Candidates is not { Count: > 0 }) return await ChooseRelinkFileAsync(owner, item.Asset.Name);
        var chooser = new Window { Title = "Elegir coincidencia", Width = 615, Height = 300,
            WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var list = new ListBox { ItemsSource = item.Candidates };
        var use = new Button { Content = "Usar archivo", IsEnabled = false, Classes = { "nle-accent" } };
        var browse = new Button { Content = "Buscar otro…" };
        var cancel = new Button { Content = "Cancelar" };
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8, Margin = new Thickness(0, 10, 0, 0) };
        footer.Children.Add(cancel);
        footer.Children.Add(browse);
        footer.Children.Add(use);
        var body = new DockPanel { Margin = new Thickness(14) };
        var header = new TextBlock { Text = item.Asset.Name, Margin = new Thickness(0, 0, 0, 10) };
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(footer, Dock.Bottom);
        body.Children.Add(header);
        body.Children.Add(footer);
        body.Children.Add(list);
        chooser.Content = body;
        list.SelectionChanged += (_, _) => use.IsEnabled = list.SelectedItem is string;
        cancel.Click += (_, _) => chooser.Close((false, (string?)null));
        browse.Click += (_, _) => chooser.Close((true, (string?)null));
        use.Click += (_, _) => chooser.Close((false, list.SelectedItem as string));
        var choice = await chooser.ShowDialog<(bool Browse, string? Path)>(owner);
        return choice.Browse ? await ChooseRelinkFileAsync(owner, item.Asset.Name) : choice.Path;
    }

    private static async Task<FolderMediaRelink.Item[]?> ReviewRelinkAsync(Window owner, Project project,
        FolderMediaRelink.Item[] items, FolderMediaRelink.Roots? roots = null, FolderMediaRelink.Item[]? remaining = null)
    {
        using var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        var dialog = new Window
        {
            Title = "Reconectar medios", Width = 680, Height = 490, MinWidth = 450, MinHeight = 320,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        dialog.Closed += (_, _) => cancellation.Cancel();
        var summary = new TextBlock { FontWeight = FontWeight.SemiBold };
        var message = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var rows = new StackPanel { Spacing = 10 };
        var cancel = new Button { Content = "Cancelar" };
        var apply = new Button { Content = "Reconectar", Classes = { "nle-accent" } };
        var search = new Button
        {
            Content = "Buscar los demás", IsVisible = roots != null, HorizontalAlignment = HorizontalAlignment.Left
        };
        if (roots != null) ToolTip.SetTip(search, roots.New);
        var busy = false;

        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        footer.Children.Add(cancel);
        footer.Children.Add(apply);
        var body = new DockPanel { Margin = new Thickness(16), LastChildFill = true };
        var top = new StackPanel { Spacing = 8, Margin = new Thickness(0, 0, 0, 10) };
        top.Children.Add(summary);
        top.Children.Add(search);
        top.Children.Add(message);
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(footer, Dock.Bottom);
        body.Children.Add(top);
        body.Children.Add(footer);
        body.Children.Add(new ScrollViewer { Content = rows, Margin = new Thickness(0, 0, 0, 10) });
        dialog.Content = body;

        void Render()
        {
            var ready = items.Count(item => item.File != null);
            var review = items.Count(item => item.File == null && item.Problem != null);
            summary.Text = $"Listos: {ready}    Por revisar: {review}    Sin encontrar: {items.Length - ready - review}";
            apply.IsEnabled = !busy && ready > 0;
            search.IsEnabled = !busy;
            rows.IsEnabled = !busy;
            rows.Children.Clear();
            for (var i = 0; i < items.Length; i++)
            {
                var index = i;
                var item = items[index];
                var row = new DockPanel { LastChildFill = true };
                var choose = new Button
                {
                    Content = item.File != null ? "Cambiar…" : "Elegir archivo…",
                    VerticalAlignment = VerticalAlignment.Center
                };
                DockPanel.SetDock(choose, Dock.Right);
                row.Children.Add(choose);
                var details = new StackPanel { Spacing = 3, Margin = new Thickness(0, 0, 10, 0) };
                details.Children.Add(new TextBlock { Text = item.Asset.Name, FontWeight = FontWeight.Medium });
                if (item.OldPath != null)
                {
                    var prior = new TextBlock { Text = item.OldPath, Opacity = .75, TextTrimming = TextTrimming.CharacterEllipsis };
                    ToolTip.SetTip(prior, item.OldPath);
                    details.Children.Add(prior);
                }
                var status = new TextBlock
                {
                    Text = item.File?.Path ?? item.Problem ?? "Sin encontrar",
                    TextWrapping = TextWrapping.Wrap
                };
                details.Children.Add(status);
                row.Children.Add(details);
                rows.Children.Add(row);
                choose.Click += async (_, _) =>
                {
                    if (busy) return;
                    busy = true;
                    message.Text = "";
                    Render();
                    try
                    {
                        var path = await ChooseCandidateAsync(dialog, item);
                        if (path != null && !token.IsCancellationRequested)
                            items[index] = await FolderMediaRelink.PickAsync(project, item, path, token);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                    catch (Exception error) { message.Text = error.Message; }
                    finally
                    {
                        busy = false;
                        if (!token.IsCancellationRequested) Render();
                    }
                };
            }
        }

        search.Click += async (_, _) =>
        {
            if (busy || roots == null || remaining == null) return;
            busy = true;
            message.Text = "Buscando en " + roots.New;
            Render();
            try
            {
                var proposed = await FolderMediaRelink.SearchAsync(project, items.Concat(remaining).ToArray(), roots, token);
                if (!token.IsCancellationRequested)
                {
                    items = proposed;
                    search.IsVisible = false;
                    message.Text = "";
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) { message.Text = error.Message; }
            finally
            {
                busy = false;
                if (!token.IsCancellationRequested) Render();
            }
        };
        cancel.Click += (_, _) => dialog.Close(null);
        apply.Click += (_, _) => dialog.Close(items.Where(item => item.File != null).ToArray());
        Render();
        return await dialog.ShowDialog<FolderMediaRelink.Item[]?>(owner);
    }
}


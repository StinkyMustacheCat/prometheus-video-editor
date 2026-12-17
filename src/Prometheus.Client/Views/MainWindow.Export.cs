using System;
using System.IO;

using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Layout;

using Prometheus.Client.Services;
using Prometheus.Core.Storage;


namespace Prometheus.Client.Views;

public partial class MainWindow
{
    private StorageCleanupDialog? _exportCleanupWindow;

    private void ShowExportCleanup(string projectId, string? projectPath, string outputPath)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (_closed || !_projectController.IsExportProjectActive(projectId, projectPath) ||
                !ExportFollowUpActions.OutputAvailable(outputPath)) return;
            if (_exportCleanupWindow is { IsVisible: true } existing) { existing.Activate(); return; }
            var dialog = new StorageCleanupDialog(_projectController, showWebDownloads: true);
            _exportCleanupWindow = dialog;
            dialog.Closed += (_, _) => _exportCleanupWindow = null;
            dialog.Show(this);
        });
    }

    private async Task ExportActiveSequenceAsync(string? outputPath = null, ExportFormat? format = null)
    {
        if (!ExportTopButton.IsEnabled) return;
        var current = _projectController.CurrentProject;
        var sequence = current.ActiveSequence;
        if (sequence == null)
        {
            StatusBarStatus.Text = "No hay montaje activo";
            return;
        }
        var stateVersion = _projectController.StateVersion;
        _projectController.Transport.Pause();
        var setup = await new ExportSetupDialog(current, _projectController.ResourceProjectPath, outputPath, format).ShowDialog<ExportSetupResult?>(this);
        if (setup == null) return;
        if (_projectController.StateVersion != stateVersion || _projectController.CurrentProject.ActiveSequenceId != sequence.Id)
        { _projectController.ReportStatus("El proyecto o montaje cambió. Abre Exportar de nuevo para comprobar los ajustes actuales."); return; }
        var path = setup.Path;
        var snapshot = ProjectStore.Clone(current);
        var history = _projectController.CaptureHistoryTarget();
        var sourceProjectPath = _projectController.ResourceProjectPath;
        var queue = _projectController.ExportQueue;
        using var cancellation = new CancellationTokenSource();
        var exportedProject = setup.ResumeProjectId ?? snapshot.Id;
        var exportedProjectPath = setup.ResumeProjectId == null ? history.ProjectPath : setup.ResumeProjectPath;
        string? inlineId;
        try
        {
            if (setup.AddToQueue)
            {
                await queue.PrepareAsync(snapshot, sourceProjectPath, history.ProjectPath, path, setup.Options, start: false,
                    followUp: setup.FollowUp);
                _projectController.ReportStatus("Añadido a la cola: " + Path.GetFileName(path));
                ShowExportQueue();
                return;
            }
            inlineId = queue.BeginInline(path, cancellation, followUp: setup.FollowUp,
                projectId: exportedProject, projectPath: exportedProjectPath, sequenceId: setup.ResumeSequenceId,
                options: setup.Options, range: setup.EffectiveRange);
            try { await _projectController.Prerender.PauseForExportAsync(); }
            catch (Exception error)
            {
                queue.UpdateInline("failed", message: error.Message);
                queue.EndInline();
                throw;
            }
        }
        catch (Exception error)
        {
            _projectController.ReportStatus("Exportación: " + error.Message);
            return;
        }

        _projectController.Transport.Pause();
        var status = new TextBlock { Text = "Preparando audio…", Margin = new Avalonia.Thickness(14, 12, 14, 6) };
        var cancel = new Button { Content = setup.Options.Recoverable ? "Pausar" : "Cancelar", HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Avalonia.Thickness(14, 4, 14, 12) };
        var body = new StackPanel();
        body.Children.Add(status);
        body.Children.Add(cancel);
        var dialog = new Window { Title = "Exportando montaje", Width = 380, Height = 110,
            CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = body };
        var finished = false;
        ExportResult? export = null;
        string? failure = null;
        cancel.Click += (_, _) => { cancellation.Cancel(); status.Text = "Cancelando…"; };
        dialog.Closing += (_, e) =>
        {
            if (finished) return;
            e.Cancel = true;
            cancellation.Cancel();
            status.Text = "Cancelando…";
        };
        MenuExportProject.IsEnabled = false;
        ExportTopButton.IsEnabled = false;
        dialog.Opened += async (_, _) =>
        {
            try
            {
                _projectController.RecordAction(history, setup.Options.Resume ? "Reanudar exportación" : "Iniciar exportación",
                    Path.GetFileName(path));
                var progress = new Progress<double>(fraction =>
                {
                    status.Text = fraction >= 0.95 ? "Uniendo vídeo y audio…" :
                        $"Exportando fotogramas… {fraction / 0.95:P0}";
                    if (!finished) queue.UpdateInline("running", fraction, status.Text);
                });
                export = await Task.Run(() => SequenceExportService.ExportGpuAsync(snapshot, path, sourceProjectPath,
                    progress: progress, cancellation: cancellation.Token, options: setup.Options), cancellation.Token);
                StatusBarStatus.Text = "Archivo exportado: " + Path.GetFileName(path) +
                    (export.VideoEncoder is { } backend ? $" · {backend}" : "");
                queue.UpdateInline("completed", 1, StatusBarStatus.Text, export);
                _projectController.RecordAction(history, "Exportar montaje", Path.GetFileName(path));
            }
            catch (OperationCanceledException)
            {
                StatusBarStatus.Text = setup.Options.Recoverable
                    ? "Exportación pausada. Puedes reanudar con el mismo destino."
                    : "Exportación cancelada";
                queue.UpdateInline(setup.Options.Recoverable ? "paused" : "cancelled", message: StatusBarStatus.Text);
                _projectController.RecordAction(history, setup.Options.Recoverable ? "Pausar exportación" : "Cancelar exportación",
                    Path.GetFileName(path));
            }
            catch (Exception ex)
            {
                failure = ex.Message;
                queue.UpdateInline("failed", message: ex.Message);
                StatusBarStatus.Text = "Exportación: " + ex.Message;
                _projectController.ReportExportFailure(snapshot.Id, path, ex.Message, history, setup.Options.Format);
            }
            finally
            {
                MenuExportProject.IsEnabled = true;
                ExportTopButton.IsEnabled = true;
                finished = true;
                queue.EndInline();
                dialog.Close();
            }
        };
        await dialog.ShowDialog(this);
        var after = export != null && setup.FollowUp is { } followUp
            ? _projectController.CompleteExport(path, exportedProject, exportedProjectPath, followUp) : null;
        if (after != null && inlineId != null) queue.RecordInlineFollowUp(inlineId, after);
        if (after?.Cleanup == "ready" && setup.FollowUp?.ShowReview == true) return;
        if (export != null || failure != null)
        {
            var result = new Window { Title = failure == null ? "Exportación terminada" : "Error de exportación", Width = 470, Height = 190,
                CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner };
            var resultBody = new StackPanel { Spacing = 12, Margin = new Avalonia.Thickness(16) };
            resultBody.Children.Add(new TextBlock { Text = failure ?? ("Archivo exportado: " + Path.GetFileName(path) +
                (export?.Encoder is { } encoder ? $" · {encoder.ToString().ToUpperInvariant()}" : "") +
                (export?.VideoEncoder is { } backend ? $" ({backend})" : "") +
                (export?.ReusedVideoFrames > 0 ? $" · {export.ReusedVideoFrames} fotogramas reutilizados" : "") +
                (export?.Warnings.Count > 0 ? $" · {export.Warnings.Count} aviso(s) de medios" : "")),
                TextWrapping = Avalonia.Media.TextWrapping.Wrap });
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
                HorizontalAlignment = HorizontalAlignment.Right };
            var openFolder = new Button { Content = "Mostrar archivo", Classes = { "nle-accent" } };
            openFolder.Click += (_, _) =>
            {
                var opened = ExportFollowUpActions.Run(path, new(Reveal: true), correctProject: false);
                if (opened.RevealError is { } message)
                    _projectController.ReportStatus("No se pudo mostrar el archivo: " + message);
                result.Close();
            };
            var close = new Button { Content = "Cerrar", Classes = { "nle-btn" } };
            close.Click += (_, _) => result.Close();
            actions.Children.Add(close);
            if (export != null) actions.Children.Add(openFolder);
            resultBody.Children.Add(actions);
            result.Content = resultBody;
            await result.ShowDialog(this);
        }
    }
}

using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Prometheus.Client.Services;
using Prometheus.Core.Model;

namespace Prometheus.Client.Panels;

public partial class MediaPoolPanelView
{
    private async Task GenerateAlphaProxyAsync(Asset asset)
    {
        var controller = _controller;
        var source = AlphaPreviewProxy.Original(asset);
        if (controller == null || source == null || TopLevel.GetTopLevel(this) is not Window owner) return;
        using var cancellation = new CancellationTokenSource();
        Task? cancelling = null;
        var finished = false;
        var message = new TextBlock { Text = "Comprobando el original…", TextWrapping = TextWrapping.Wrap };
        var progress = new ProgressBar { Minimum = 0, Maximum = 1, IsIndeterminate = true };
        var cancel = new Button { Content = "Cancelar", HorizontalAlignment = HorizontalAlignment.Right };
        var dialog = new Window
        {
            Title = "Proxy con alfa · " + asset.Name,
            Width = 420, Height = 160, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel { Spacing = 12, Margin = new Thickness(16), Children = { message, progress, cancel } }
        };
        void Cancel()
        {
            cancelling ??= cancellation.CancelAsync();
            cancel.IsEnabled = false;
            message.Text = "Cancelando…";
        }
        cancel.Click += (_, _) => Cancel();
        dialog.Closing += (_, _) => { if (!finished) Cancel(); };
        var updates = new Progress<AlphaPreviewProxy.Update>(update =>
        {
            if (finished || cancelling != null) return;
            message.Text = update.Stage switch
            {
                "encoding" => "Generando el archivo de previsualización…",
                "checking_timestamps" => "Comprobando tiempos y formato alfa…",
                _ => "Comprobando el original…"
            };
            progress.IsIndeterminate = update.Fraction == null;
            if (update.Fraction is { } fraction) progress.Value = fraction;
        });
        dialog.Show(owner);
        try
        {
            var generated = await AlphaPreviewProxy.GenerateAsync(source, updates, cancellation.Token);
            controller.ReportStatus($"Proxy con alfa listo · {generated.Width}×{generated.Height} · {asset.Name}");
        }
        catch (OperationCanceledException) { controller.ReportStatus("Generación del proxy cancelada."); }
        catch (Exception error)
        {
            controller.ReportStatus("Proxy con alfa: " + error.Message);
            controller.ReportNotice("alpha-proxy:" + asset.Id, "No se pudo generar el proxy con alfa", error.Message);
        }
        finally
        {
            finished = true;
            if (cancelling != null) await cancelling;
            if (dialog.IsVisible) dialog.Close();
        }
    }
}

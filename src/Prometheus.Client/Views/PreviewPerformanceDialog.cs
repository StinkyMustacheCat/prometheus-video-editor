using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Prometheus.Client.Services;

namespace Prometheus.Client.Views;

internal sealed class PreviewPerformanceDialog : Window
{
    internal PreviewPerformanceDialog(long? adapterLuid)
    {
        Title = "Rendimiento de la previsualización";
        Width = 580;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var status = new TextBlock { Name = "PreviewPerformanceStatus", Text = "Preparando la prueba…",
            TextWrapping = TextWrapping.Wrap };
        var measurements = new TextBlock { Name = "PreviewPerformanceMeasurements", IsVisible = false,
            TextWrapping = TextWrapping.Wrap };
        var progressBar = new ProgressBar { IsIndeterminate = true };
        var close = new Button { Content = "Cancelar", Name = "ClosePreviewPerformance", IsCancel = true };
        var apply = new Button { Content = "Aplicar recomendación", Name = "ApplyPreviewPerformance", IsVisible = false };
        var cancel = new CancellationTokenSource();
        var token = cancel.Token;
        var running = true;

        Closing += (_, args) =>
        {
            if (!running) return;
            args.Cancel = true;
            cancel.Cancel();
            close.IsEnabled = false;
            status.Text = "Cancelando la prueba…";
        };
        close.Click += (_, _) => Close(false);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right, Children = { close, apply } };
        Content = new StackPanel { Margin = new Thickness(20), Spacing = 12, Children =
        {
            new TextBlock { Text = "Probar rendimiento", FontSize = 21, FontWeight = FontWeight.Bold },
            new TextBlock { Text = "Mide la composición de tres capas con transparencia y un efecto. El resultado orienta la previsualización. Los códecs y los proyectos más complejos pueden dar resultados distintos.",
                TextWrapping = TextWrapping.Wrap },
            new TextBlock { Text = $"Ajuste actual · {PreviewUserSettings.QualityLabels[PreviewUserSettings.QualityIndex]} · {PreviewUserSettings.RefreshRates[PreviewUserSettings.RefreshIndex]} FPS" },
            status, progressBar, measurements, actions
        } };

        Opened += async (_, _) =>
        {
            var progress = new Progress<string>(text => { if (running && !token.IsCancellationRequested) status.Text = text; });
            try
            {
                var result = await Task.Run(() => PreviewPerformanceTest.Run(adapterLuid, progress, token), token);
                if (token.IsCancellationRequested) return;
                measurements.Text = result.Adapter + "\n" +
                    string.Join("\n", result.Samples.Select(sample =>
                        $"{sample.Width} × {sample.Height} · {sample.P95Milliseconds:0.0} ms o menos en el 95 % de los fotogramas ({sample.Frames} medidos)"));
                measurements.IsVisible = true;
                if (result.Recommendation is { } recommendation)
                {
                    status.Text = "Recomendación · " + recommendation.Label;
                    apply.IsVisible = true;
                    apply.Click += (_, _) =>
                    {
                        PreviewUserSettings.Set(recommendation.QualityIndex, recommendation.RefreshIndex);
                        Close(true);
                    };
                }
                else status.Text = "La prueba no encontró una calidad con margen suficiente. Puedes repetirla con menos tareas abiertas.";
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error)
            {
                status.Text = "No se pudo completar la prueba. " + error.Message;
            }
            finally
            {
                running = false;
                progressBar.IsVisible = false;
                close.Content = "Cerrar";
                close.IsEnabled = true;
                var canceled = token.IsCancellationRequested;
                cancel.Dispose();
                if (canceled) Close(false);
            }
        };
    }
}

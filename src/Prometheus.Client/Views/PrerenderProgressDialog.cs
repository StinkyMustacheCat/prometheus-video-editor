using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Prometheus.Client.Services;

namespace Prometheus.Client.Views;

internal sealed class PrerenderProgressDialog : Window
{
    private readonly PrerenderController _controller;
    private readonly TextBlock _status = new() { Text = "Calculando tramos pendientes…" };
    private readonly ProgressBar _progress = new() { IsIndeterminate = true };
    private readonly Button _cancel = new() { Content = "Detener", IsCancel = true,
        HorizontalAlignment = HorizontalAlignment.Right };

    public PrerenderProgressDialog(PrerenderController controller)
    {
        _controller = controller;
        Title = "Preprocesado manual";
        Width = 370;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Content = new StackPanel { Spacing = 12, Margin = new Thickness(18),
            Children = { _status, _progress, _cancel } };
        _cancel.Click += (_, _) => Cancel();
        Closing += (_, args) =>
        {
            if (!_controller.ManualEditLocked) return;
            args.Cancel = true;
            Cancel();
        };
        _controller.Changed += Update;
        Closed += (_, _) => _controller.Changed -= Update;
    }

    private void Update()
    {
        if (!_controller.ManualEditLocked) { Close(); return; }
        if (!_cancel.IsEnabled || _controller.LastJob is not { Automatic: false, State: "running", Total: > 0 } job)
            return;
        _status.Text = $"Tramos listos: {job.Completed} de {job.Total}";
        _progress.IsIndeterminate = false;
        _progress.Maximum = job.Total.Value;
        _progress.Value = job.Completed;
    }

    private void Cancel()
    {
        _status.Text = "Deteniendo el preprocesado…";
        _cancel.IsEnabled = false;
        _controller.Stop();
    }
}

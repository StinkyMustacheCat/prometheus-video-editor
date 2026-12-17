using Prometheus.Client.Services;

namespace Prometheus.Client.Views;

public partial class MainWindow
{
    private ExportQueueWindow? _exportQueueWindow;
    private bool _closingExportQueue;

    private void ShowExportQueue()
    {
        if (_closed) return;
        if (_exportQueueWindow != null)
        {
            _exportQueueWindow.Activate();
            return;
        }
        var window = new ExportQueueWindow(_projectController.ExportQueue);
        _exportQueueWindow = window;
        window.Closed += (_, _) => _exportQueueWindow = null;
        window.Show(this);
    }
}

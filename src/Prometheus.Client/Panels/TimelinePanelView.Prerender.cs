using System.Linq;
using Avalonia.Controls;
using Prometheus.Client.Views;

namespace Prometheus.Client.Panels;

public partial class TimelinePanelView
{
    private void SetupPrerender()
    {
        PrerenderStrip.Timeline = TimelineCanvas;
        var red = new MenuItem { Header = "Prerenderizar tramos rojos" };
        var all = new MenuItem { Header = "Prerenderizar rango completo" };
        var cancel = new MenuItem { Header = "Detener prerender" };
        var settings = new MenuItem { Header = "Ajustes de prerenderización…" };
        red.Click += (_, _) => StartPrerender(heavyOnly: true);
        all.Click += (_, _) => StartPrerender(heavyOnly: false);
        cancel.Click += (_, _) => _controller?.Prerender.Stop();
        settings.Click += async (_, _) =>
        {
            if (_controller != null)
                await new PrerenderSettingsDialog(_controller.Prerender).ShowDialog(_controller.OwnerWindow);
        };
        var menu = new ContextMenu { ItemsSource = new Control[] { red, all, cancel, new Separator(), settings } };
        menu.Opening += (_, _) =>
        {
            var busy = _controller?.Prerender.Busy == true;
            red.IsEnabled = all.IsEnabled = _controller?.Prerender.CanStartManual == true;
            cancel.IsEnabled = busy;
        };
        PrerenderStrip.ContextMenu = menu;
    }

    private void UpdatePrerenderStrip()
    {
        if (_controller == null) return;
        PrerenderGrid.IsVisible = _controller.Prerender.Settings.Enabled && _controller.Prerender.Bars.Count > 0;
        PrerenderStrip.Update(_controller.Prerender.Bars);
    }

    private void StartPrerender(bool heavyOnly)
    {
        if (_controller != null)
            _ = _controller.Prerender.StartManualAsync(heavyOnly, TimelineCanvas.Selection.SelectedClipIds.ToArray());
    }
}

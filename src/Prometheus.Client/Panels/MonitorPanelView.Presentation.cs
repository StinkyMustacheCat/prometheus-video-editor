using Avalonia.Controls;

namespace Prometheus.Client.Panels;

public partial class MonitorPanelView
{
    private bool _presenting;

    internal void MoveViewportToPresentation(Grid destination)
    {
        _presenting = true;
        ViewportHost.IsHitTestVisible = false;
        PreviewEditingOverlays.IsVisible = false;
        ChromaPickHint.Opacity = 0;
        MonitorLayout.Children.Remove(ViewportHost);
        Grid.SetRow(ViewportHost, 0);
        destination.Children.Add(ViewportHost);
        FitSequenceFrame();
    }

    internal void RestoreViewport(Grid presentation)
    {
        presentation.Children.Remove(ViewportHost);
        Grid.SetRow(ViewportHost, 1);
        MonitorLayout.Children.Add(ViewportHost);
        ChromaPickHint.Opacity = 1;
        PreviewEditingOverlays.IsVisible = true;
        ViewportHost.IsHitTestVisible = true;
        _presenting = false;
        FitSequenceFrame();
        PresentationButton.Focus();
    }
}

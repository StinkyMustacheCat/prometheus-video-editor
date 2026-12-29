using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Prometheus.Client.Services;

namespace Prometheus.Client.Views;

public partial class MainWindow
{
    private void SetupDownloadsButton()
    {
        var rows = new StackPanel { Spacing = 10 };
        var flyout = new Flyout
        {
            Placement = PlacementMode.BottomEdgeAlignedRight,
            Content = new ScrollViewer { Width = 340, MaxHeight = 400, Content = rows }
        };

        void Refresh()
        {
            var assets = _projectController.CurrentProject.Assets
                .Where(asset => asset.Source.Kind == "web" && WebMediaService.GetState(asset.Id) != null).ToArray();
            DownloadsRing.IsVisible = assets.Any(asset => WebMediaService.IsDownloading(asset.Id));
            if (!flyout.IsOpen) return;

            rows.Children.Clear();
            if (assets.Length == 0)
                rows.Children.Add(new TextBlock { Text = "No hay descargas en este proyecto." });
            foreach (var asset in assets)
            {
                var state = WebMediaService.GetState(asset.Id);
                if (state == null) continue;
                var entry = new StackPanel { Spacing = 4 };
                entry.Children.Add(new TextBlock { Text = asset.Name, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeight.SemiBold });
                entry.Children.Add(new TextBlock { Text = state.Message, TextWrapping = TextWrapping.Wrap });
                if (state.Percent is { } percent)
                    entry.Children.Add(new ProgressBar { Minimum = 0, Maximum = 100, Value = percent });
                if (WebMediaService.IsDownloading(asset.Id))
                {
                    var cancel = new Button { Content = "Cancelar", Classes = { "nle-btn" } };
                    cancel.Click += (_, _) => WebMediaService.Cancel(asset.Id);
                    entry.Children.Add(cancel);
                }
                else if (state.Stage is "cancelled" or "failed")
                {
                    var retry = new Button { Content = "Reintentar", Classes = { "nle-btn" } };
                    retry.Click += async (_, _) => await WebMediaService.ResolveAsync(_projectController, asset.Id, redownload: true);
                    entry.Children.Add(retry);
                }
                rows.Children.Add(entry);
            }
        }

        void OnDownloadChanged(string _) => Refresh();

        DownloadsButton.Flyout = flyout;
        flyout.Opened += (_, _) => Refresh();
        WebMediaService.StateChanged += OnDownloadChanged;
        _projectController.StateChanged += Refresh;
        Closed += (_, _) =>
        {
            WebMediaService.StateChanged -= OnDownloadChanged;
            _projectController.StateChanged -= Refresh;
        };
    }
}

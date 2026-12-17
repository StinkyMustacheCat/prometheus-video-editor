using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Prometheus.Client.Services;
using Prometheus.Core.Model;

namespace Prometheus.Client.Views;

internal sealed class PrerenderSettingsDialog : Window
{
    internal PrerenderSettingsDialog(PrerenderController controller)
    {
        var settings = controller.Settings;
        Title = "Ajustes de prerenderización";
        Width = 440;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var enabled = new CheckBox { Content = "Activar prerender", IsChecked = settings.Enabled };
        var automatic = new CheckBox { Content = "Prerenderizar en reposo", IsChecked = settings.Automatic };
        var idle = new NumericUpDown { Value = settings.IdleSeconds, Minimum = 1, Maximum = 60, Increment = 1, FormatString = "0" };
        var resolutions = new[] { 0 }.Concat(CanvasResolutions.Levels).ToArray();
        var resolution = new ComboBox { ItemsSource = resolutions.Select(n => n == 0 ? "Del montaje" : n + " px · lado corto").ToArray(),
            SelectedIndex = Array.IndexOf(resolutions, settings.ShortEdge), HorizontalAlignment = HorizontalAlignment.Stretch };
        var format = new ComboBox { ItemsSource = new[] { "MP4 · H.264", "MOV · ProRes 4444 con transparencia" },
            SelectedIndex = settings.Format == ExportFormat.ProRes4444 ? 1 : 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        var encoder = new ComboBox { ItemsSource = new[] { "Automático", "GPU", "CPU" },
            SelectedIndex = (int)settings.Encoder, HorizontalAlignment = HorizontalAlignment.Stretch };
        var bitrate = new NumericUpDown { Value = settings.VideoMbps, Minimum = 0, Maximum = 100, Increment = 1, FormatString = "0" };
        var h264Options = new StackPanel { Spacing = 8, Children = {
            new TextBlock { Text = "Codificador" }, encoder,
            new TextBlock { Text = "Bitrate (Mb/s) · 0 para Equilibrada" }, bitrate } };
        var formatNote = new TextBlock { Text = "Conserva el canal alfa, codifica en CPU y ocupa más espacio que H.264.",
            TextWrapping = TextWrapping.Wrap };
        void UpdateFormat()
        {
            var alpha = format.SelectedIndex == 1;
            h264Options.IsVisible = !alpha;
            formatNote.IsVisible = alpha;
        }
        format.SelectionChanged += (_, _) => UpdateFormat();
        UpdateFormat();
        var budget = new NumericUpDown { Value = settings.DiskMiB, Minimum = 128, Maximum = 32768, Increment = 128, FormatString = "0" };
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.OrangeRed };
        var cancel = new Button { Content = "Cancelar", Classes = { "nle-btn" } };
        cancel.Click += (_, _) => Close();
        var save = new Button { Content = "Aplicar", Classes = { "nle-accent" } };
        save.Click += (_, _) =>
        {
            try
            {
                controller.Apply(new(enabled.IsChecked == true, resolutions[resolution.SelectedIndex],
                    (int)(bitrate.Value ?? 0), (ExportEncoder)encoder.SelectedIndex, (int)(budget.Value ?? 4096),
                    automatic.IsChecked == true, (int)(idle.Value ?? 5),
                    format.SelectedIndex == 1 ? ExportFormat.ProRes4444 : ExportFormat.Mp4, settings.PausedForStorage));
                Close();
            }
            catch (Exception failure) { error.Text = failure.Message; }
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, save } };
        Content = new StackPanel { Spacing = 8, Margin = new Thickness(18),
            Children = { enabled, automatic, new TextBlock { Text = "Espera base en segundos · aumenta con ediciones seguidas" },
                idle, new TextBlock { Text = "Formato de prerender" }, format, formatNote,
                new TextBlock { Text = "Resolución de salida" }, resolution,
                h264Options, new TextBlock { Text = "Límite de caché (MiB)" }, budget, error, buttons } };
    }
}

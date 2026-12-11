using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using SkiaSharp;

namespace Prometheus.Client.Panels;

public partial class PropertiesPanelView
{
    private static readonly Lazy<string[]> InstalledFontNames = new(() => SKFontManager.Default.FontFamilies
        .Where(name => !string.IsNullOrWhiteSpace(name)).Distinct(StringComparer.CurrentCultureIgnoreCase)
        .OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase).ToArray());

    private void ShowFontPicker()
    {
        var clipId = _selectedId;
        if (clipId == null) return;
        var sample = TextContentBox.Text?.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault()?.Trim();
        if (string.IsNullOrEmpty(sample)) sample = "Aa 123 · ñ Á";
        var search = new TextBox { Watermark = "Buscar fuente", Height = 32 };
        var list = new ListBox { Height = 284, ItemTemplate = new FuncDataTemplate<string>((font, _) =>
        {
            var row = new StackPanel { Spacing = 1, Margin = new Thickness(2, 3) };
            row.Children.Add(new TextBlock { Text = font, FontSize = 10, Foreground = Brushes.LightGray });
            row.Children.Add(new TextBlock { Text = sample, FontFamily = new FontFamily(font!),
                FontWeight = FontWeight.Bold, FontSize = 21, TextTrimming = TextTrimming.CharacterEllipsis });
            return row;
        }, true) };
        var apply = new Button { Content = "Aplicar fuente", HorizontalAlignment = HorizontalAlignment.Right };
        var flyout = new Flyout { Content = new StackPanel { Width = 300, Spacing = 6, Children = { search, list, apply } } };

        void Filter()
        {
            var filter = search.Text?.Trim() ?? "";
            var names = InstalledFontNames.Value.Where(font =>
                font.Contains(filter, StringComparison.CurrentCultureIgnoreCase)).ToArray();
            list.ItemsSource = names;
            list.SelectedItem = names.FirstOrDefault(font => string.Equals(font, TextFontBox.Text,
                StringComparison.CurrentCultureIgnoreCase)) ?? names.FirstOrDefault();
            apply.IsEnabled = names.Length != 0;
        }
        void UseFont()
        {
            if (list.SelectedItem is not string font || _selectedId != clipId) return;
            TextFontBox.Text = font;
            CommitTextEdits();
            flyout.Hide();
        }
        search.TextChanged += (_, _) => Filter();
        search.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Down && list.ItemCount > 0) { list.Focus(); e.Handled = true; }
            if (e.Key == Key.Enter) { UseFont(); e.Handled = true; }
        };
        list.KeyDown += (_, e) => { if (e.Key == Key.Enter) { UseFont(); e.Handled = true; } };
        list.DoubleTapped += (_, _) => UseFont();
        apply.Click += (_, _) => UseFont();
        flyout.Opened += (_, _) => search.Focus();
        Filter();
        flyout.ShowAt(TextFontPicker);
    }
}

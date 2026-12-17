using System;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using SkiaSharp;

namespace Prometheus.Client.Panels;

internal static class FontFamilyPicker
{
    private static readonly Lazy<string[]> InstalledFontNames = new(() => SKFontManager.Default.FontFamilies
        .Where(name => !string.IsNullOrWhiteSpace(name)).Distinct(StringComparer.CurrentCultureIgnoreCase)
        .OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase).ToArray());

    internal static Grid WithField(TextBox field, string label, Action<string>? afterSelection = null)
    {
        var button = new Button { Content = "Fuentes ▾", FontSize = 10, Margin = new Thickness(4, 0, 0, 0) };
        AutomationProperties.SetName(button, "Fuentes · " + label);
        ToolTip.SetTip(button, "Buscar fuentes y ver cada nombre en su propia tipografía");
        button.Click += (_, _) => Show(button, field.Text, selected =>
        {
            if (field.GetVisualRoot() == null) return;
            field.Text = selected;
            afterSelection?.Invoke(selected);
        });
        Grid.SetColumn(button, 1);
        return new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { field, button } };
    }

    internal static void Show(Control anchor, string? currentFont, Action<string> selected)
    {
        var search = new TextBox { Watermark = "Buscar fuente", Height = 32 };
        var list = new ListBox
        {
            Height = 284,
            ItemTemplate = new FuncDataTemplate<string>((font, _) => new TextBlock
            {
                Text = font,
                FontFamily = new FontFamily(font!),
                FontWeight = FontWeight.Normal,
                FontSize = 20,
                Margin = new Thickness(2, 3),
                TextTrimming = TextTrimming.CharacterEllipsis
            }, true)
        };
        var apply = new Button { Content = "Aplicar fuente", HorizontalAlignment = HorizontalAlignment.Right };
        var flyout = new Flyout
        {
            Content = new StackPanel { Width = 300, Spacing = 6, Children = { search, list, apply } }
        };

        void Filter()
        {
            var filter = search.Text?.Trim() ?? "";
            var names = InstalledFontNames.Value.Where(font =>
                font.Contains(filter, StringComparison.CurrentCultureIgnoreCase)).ToArray();
            list.ItemsSource = names;
            list.SelectedItem = names.FirstOrDefault(font => string.Equals(font, currentFont,
                StringComparison.CurrentCultureIgnoreCase)) ?? names.FirstOrDefault();
            apply.IsEnabled = names.Length != 0;
        }

        void UseFont()
        {
            if (list.SelectedItem is not string font) return;
            selected(font);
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
        flyout.ShowAt(anchor);
    }
}

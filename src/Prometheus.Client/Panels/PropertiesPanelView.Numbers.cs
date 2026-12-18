using System;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;

namespace Prometheus.Client.Panels;

public partial class PropertiesPanelView
{
    private void InitializeNumericEntries()
    {
        AddNumberEntry(PosXSlider, PosXText);
        AddNumberEntry(PosYSlider, PosYText);
        AddNumberEntry(AnchorXSlider, AnchorXText, "%", 100);
        AddNumberEntry(AnchorYSlider, AnchorYText, "%", 100);
        AddNumberEntry(ScaleXSlider, ScaleXText, "%", 100);
        AddNumberEntry(ScaleYSlider, ScaleYText, "%", 100);
        AddNumberEntry(OpacitySlider, OpacityText, "%", 100);
        AddNumberEntry(GainSlider, GainText, " dB");
        AddNumberEntry(BalanceSlider, BalanceText);
        AddNumberEntry(MaskFeatherSlider, MaskFeatherText, " px");
        AddNumberEntry(MaskExpandSlider, MaskExpandText, " px");
        AddNumberEntry(BrightnessSlider, BrightnessText);
        AddNumberEntry(ContrastSlider, ContrastText);
        AddNumberEntry(SaturationSlider, SaturationText);
        AddNumberEntry(ExposureStopsSlider, ExposureStopsText, " EV");
        AddNumberEntry(ExposureBlackSlider, ExposureBlackText);
        AddNumberEntry(LevelsBlackSlider, LevelsBlackText);
        AddNumberEntry(LevelsWhiteSlider, LevelsWhiteText);
        AddNumberEntry(LevelsGammaSlider, LevelsGammaText);
        AddNumberEntry(TextSizeSlider, TextSizeValue);
        AddNumberEntry(TextOutlineSlider, TextOutlineValue, " px");
        AddNumberEntry(TextShadowSlider, TextShadowValue, "%", 100);
        AddNumberEntry(TextXSlider, TextXValue, "%", 100);
        AddNumberEntry(TextYSlider, TextYValue, "%", 100);
        AddNumberEntry(TextWidthSlider, TextWidthValue, "%", 100);
    }

    private void AddNumberEntry(Slider slider, TextBlock display, string unit = "", double scale = 1,
        string? parameterName = null)
    {
        if (display.Parent is not Grid row) return;
        var index = row.Children.IndexOf(display);
        parameterName ??= row.Children.OfType<TextBlock>().FirstOrDefault(label => label != display)?.Text;
        row.Children.RemoveAt(index);
        var button = new Button
        {
            Content = display, Padding = new Thickness(1, 0), BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center, MinHeight = 18,
            [!IsEnabledProperty] = slider[!IsEnabledProperty]
        };
        Grid.SetColumn(button, Grid.GetColumn(display));
        Grid.SetRow(button, Grid.GetRow(display));
        row.Children.Insert(index, button);
        var action = string.IsNullOrWhiteSpace(parameterName) ? "Editar valor" : $"Editar valor de {parameterName}";
        AutomationProperties.SetName(button, action);
        if (slider.Name != null) AutomationProperties.SetAutomationId(button, slider.Name + "NumberEntry");
        ToolTip.SetTip(button, action);

        button.Click += (_, _) =>
        {
            var clipId = _selectedId;
            var edit = new TextBox { Text = Format(slider.Value * scale), MinWidth = 140 };
            AutomationProperties.SetAutomationId(edit, "SliderNumberInput");
            var bounds = $"{Format(slider.Minimum * scale)} a {Format(slider.Maximum * scale)}{unit}";
            var details = new TextBlock { Text = bounds, FontSize = 11 };
            var apply = new Button { Content = "Aplicar", HorizontalAlignment = HorizontalAlignment.Right };
            var panel = new StackPanel { Spacing = 5, Children = { edit, details, apply } };
            var flyout = new Flyout { Content = panel };
            AutomationProperties.SetName(edit, action);
            apply.Click += (_, _) => Apply();
            edit.KeyDown += (_, args) =>
            {
                if (args.Key == Key.Enter) { args.Handled = true; Apply(); }
            };
            flyout.Opened += (_, _) => { edit.Focus(); edit.SelectAll(); };
            flyout.ShowAt(button);

            void Apply()
            {
                if (clipId != _selectedId || !slider.IsEffectivelyEnabled || !slider.IsEffectivelyVisible)
                {
                    flyout.Hide();
                    return;
                }
                var text = edit.Text?.Trim();
                var valid = double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out var value) ||
                    double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
                if (!valid || !double.IsFinite(value) || value < slider.Minimum * scale || value > slider.Maximum * scale)
                {
                    details.Text = "Ingresa un valor entre " + bounds;
                    edit.Focus();
                    return;
                }
                slider.Value = value / scale;
                flyout.Hide();
            }
        };
    }

    private static string Format(double value) => value.ToString("0.########", CultureInfo.CurrentCulture);
}

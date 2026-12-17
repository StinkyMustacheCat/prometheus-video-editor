using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Prometheus.Client.Panels;
using Prometheus.Core.Model;

namespace Prometheus.Client.Services;

public partial class ProjectController
{
    internal async Task EditSolidColorAsync(string? assetId = null)
    {
        var project = CurrentProject;
        var sequence = project.ActiveSequence;
        var original = project.Assets.FirstOrDefault(asset => asset.Id == assetId);
        if (sequence == null || assetId != null && original?.SolidColor == null) return;
        var input = new ColorField { Hex = original?.SolidColor ?? "#202020", ShowEyedropper = false };
        var label = assetId == null ? "Crear color sólido" : "Editar color sólido";
        var status = new TextBlock { Foreground = Brushes.OrangeRed, TextWrapping = TextWrapping.Wrap };
        var apply = new Button { Content = assetId == null ? "Crear" : "Aplicar", IsDefault = true };
        var cancel = new Button { Content = "Cancelar", IsCancel = true };
        var dialog = new Window
        {
            Title = label, Width = 365, Height = 175, CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel { Margin = new Thickness(14), Spacing = 8, Children =
            {
                input,
                new TextBlock { Text = assetId == null ? "Se añade a la bandeja de medios." : "Se actualiza en todos los usos de este medio.",
                    Foreground = Brushes.LightGray, TextWrapping = TextWrapping.Wrap },
                status,
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8, Children = { cancel, apply } }
            }}
        };
        apply.Click += (_, _) =>
        {
            try { dialog.Close(GeneratedSolidColor.Normalize(input.Hex)); }
            catch (ArgumentException error) { status.Text = error.Message; }
        };
        cancel.Click += (_, _) => dialog.Close(null);
        var color = await dialog.ShowDialog<string?>(OwnerWindow);
        if (color == null || CurrentProject.Id != project.Id || CurrentProject.ActiveSequenceId != sequence.Id) return;
        try
        {
            UndoRedo.Commit(candidate =>
            {
                if (assetId == null)
                {
                    candidate.Assets.Add(GeneratedSolidColor.Create(color, sequence.Width, sequence.Height));
                    return;
                }
                var target = candidate.Assets.FirstOrDefault(asset => asset.Id == assetId && asset.SolidColor != null);
                if (target == null) throw new InvalidOperationException("El color sólido ya no está disponible.");
                UpdateSolidColor(candidate, target, color);
            }, label);
            ReportStatus(assetId == null ? "Color sólido añadido a Medios" : "Color sólido actualizado");
        }
        catch (InvalidOperationException error) { ReportStatus(error.Message); }
    }

    internal static void UpdateSolidColor(Project project, Asset target, string color)
    {
        if (target.SolidColor == null) throw new InvalidOperationException("El medio no es un color sólido.");
        var oldName = target.Name;
        GeneratedSolidColor.SetColor(target, color);
        foreach (var montage in project.Sequences) UpdateNames(montage.Clips, oldName, target.Name, target.Id);
    }

    private static void UpdateNames(IEnumerable<Clip> clips, string previous, string name, string assetId)
    {
        foreach (var clip in clips)
        {
            if (clip.AssetId == assetId && clip.Name == previous) clip.Name = name;
            if (clip.NestedContent is { } nested) UpdateNames(nested.Clips, previous, name, assetId);
        }
    }
}

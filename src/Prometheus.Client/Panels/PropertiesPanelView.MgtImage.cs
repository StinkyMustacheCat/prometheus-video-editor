using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Prometheus.Client.Services;
using Prometheus.Core.Model;

namespace Prometheus.Client.Panels;

public partial class PropertiesPanelView
{
    private Control CreateMgtImageField(MgtParameter parameter)
    {
        var field = new MgtImageField(parameter);
        field.Embedded.SelectionChanged += (_, _) =>
        {
            if (!_mgtSyncing && field.Embedded.SelectedIndex >= 0)
                SaveMgtParameter(parameter, field.Options[field.Embedded.SelectedIndex]);
        };
        field.Load.Click += async (_, _) => await LoadMgtImageAsync(parameter, field.Load);
        field.Reset.Click += (_, _) =>
        {
            if (_controller is not { } controller || _selectedId is not { } clipId) return;
            controller.UndoRedo.Commit(project => Locate(project, clipId)?.Clip.MgtOverrides.Remove(parameter.Id),
                "Restablecer " + parameter.Label);
        };
        return field;
    }

    private async Task LoadMgtImageAsync(MgtParameter parameter, Button button)
    {
        if (_controller is not { } controller || _selectedId is not { } clipId ||
            Locate(controller.CurrentProject, clipId)?.Clip is not { } clip ||
            TopLevel.GetTopLevel(button) is not { } top) return;
        var projectId = controller.CurrentProject.Id;
        var assetId = clip.AssetId;
        var projectPath = controller.CurrentProjectPath;
        button.IsEnabled = false;
        try
        {
            var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Elegir imagen MGT",
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("Imágenes (PNG, JPEG, WebP)")
                    { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp"] }]
            });
            if (files.Count == 0) return;
            var path = files[0].TryGetLocalPath() ?? throw new IOException("Selecciona un archivo de imagen local.");
            var resource = await Task.Run(() => MgtImageStore.Import(path, projectPath));
            if (controller.CurrentProject.Id != projectId || controller.CurrentProjectPath != projectPath ||
                _selectedId != clipId || Locate(controller.CurrentProject, clipId)?.Clip.AssetId != assetId)
                throw new InvalidOperationException("Cambió la selección o el proyecto. Vuelve a elegir la imagen.");
            var value = JsonSerializer.SerializeToElement(new { image_resource = resource.Id, name = Path.GetFileName(path) });
            controller.UndoRedo.Commit(project =>
            {
                var target = Locate(project, clipId)!.Clip;
                var stored = project.EffectResources.FindIndex(r => r.Kind == MgtImageStore.Kind && r.Id == resource.Id);
                if (stored < 0) project.EffectResources.Add(resource);
                else project.EffectResources[stored] = resource;
                target.MgtOverrides[parameter.Id] = value;
                MgtImageStore.CheckBudget(MgtImageStore.Bindings(project, target.MgtOverrides, projectPath));
            }, "Cargar imagen · " + parameter.Label);
            controller.ReportStatus("Imagen MGT cargada: " + Path.GetFileName(path));
        }
        catch (Exception error)
        {
            controller.ReportStatus("Imagen MGT: " + error.Message);
        }
        finally { button.IsEnabled = true; }
    }

    private sealed class MgtImageField : StackPanel
    {
        internal readonly List<string> Options;
        internal readonly ComboBox Embedded = new() { FontSize = 10, HorizontalAlignment = HorizontalAlignment.Stretch };
        internal readonly Button Load = new() { Classes = { "nle-btn" } };
        internal readonly Button Reset = new() { Content = "Restablecer", Classes = { "nle-btn" } };
        private readonly TextBlock _imageName = new() { FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis };
        private readonly string _label;

        internal MgtImageField(MgtParameter parameter)
        {
            Spacing = 4;
            _label = parameter.Label;
            Options = parameter.Options;
            Embedded.ItemsSource = Options.Select(item => item.Length == 0 ? "Sin imagen" : item).ToArray();
            Embedded.PlaceholderText = "Elegir imagen de la plantilla";
            Embedded.IsVisible = Options.Count > 1 || Options.Any(item => item.Length > 0);
            AutomationProperties.SetName(Embedded, "Imágenes de la plantilla · " + parameter.Label);
            AutomationProperties.SetName(Reset, "Restablecer · " + parameter.Label);
            ToolTip.SetTip(Reset, "Recuperar la imagen de la plantilla");
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            buttons.Children.Add(Load);
            buttons.Children.Add(Reset);
            Children.Add(_imageName);
            Children.Add(Embedded);
            Children.Add(buttons);
        }

        internal void Refresh(JsonElement value, bool modified)
        {
            var imported = MgtImageStore.TryGetImage(value, out _, out var label);
            var selected = value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
            Embedded.SelectedIndex = imported ? -1 : Options.IndexOf(selected);
            _imageName.IsVisible = imported || !Embedded.IsVisible;
            _imageName.Text = imported ? label : selected.Length > 0 ? selected : "Sin imagen";
            ToolTip.SetTip(_imageName, _imageName.Text);
            Load.Content = imported || selected.Length > 0 ? "Reemplazar…" : "Cargar imagen…";
            AutomationProperties.SetName(Load, Load.Content + " · " + _label);
            Reset.IsVisible = modified;
        }
    }
}

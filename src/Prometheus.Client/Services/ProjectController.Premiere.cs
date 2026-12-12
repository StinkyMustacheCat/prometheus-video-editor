using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Prometheus.Core.Storage;

namespace Prometheus.Client.Services;

public partial class ProjectController
{
    public async Task ImportPremiereXmlAsync()
    {
        try
        {
            var guard = BeginOpen();
            var files = await _ownerWindow.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Importar XML de Premiere",
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("XML de intercambio (*.xml)") { Patterns = ["*.xml"] }]
            });
            if (files.Count == 0) return;
            var path = files[0].TryGetLocalPath() ?? throw new IOException("Selecciona un archivo XML local.");
            var document = await Task.Run(() => PremiereXmlDocument.Read(path));
            VerifyOpen(guard);
            var names = document.SequenceNames;
            var index = names.Count == 1 ? 0 : await ChoosePremiereSequenceAsync(names);
            if (index < 0) return;
            VerifyOpen(guard);
            if (!await ConfirmDiscardChangesAsync("importar un montaje de Premiere")) return;
            guard = AfterOpenConsent(guard);

            ReportStatus("Importando montaje de Premiere…");
            var result = await Task.Run(() => document.ConvertSequence(index));
            var warnings = result.Warnings.ToList();
            foreach (var asset in result.Project.Assets)
            {
                var mediaPath = asset.EffectiveLocator?.Path;
                if (mediaPath == null || !File.Exists(mediaPath)) continue;
                try
                {
                    var probe = await LocalMediaService.ProbeAsync(mediaPath);
                    ProjectMediaRecovery.Relink(result.Project, asset, mediaPath, probe);
                    asset.PresentationOrigin = probe.PresentationOrigin;
                    foreach (var stream in asset.Streams)
                    {
                        var match = probe.Streams.FirstOrDefault(item => item.Kind == stream.Kind && item.Ordinal == stream.Ordinal);
                        if (match == null) continue;
                        stream.PtsOrigin = match.PtsOrigin;
                        stream.PixelFormat = match.PixelFormat;
                    }
                }
                catch (Exception error) when (error is IOException or System.Text.Json.JsonException or InvalidDataException or
                    TimeoutException or ArgumentException or NotSupportedException or InvalidOperationException or UnauthorizedAccessException)
                {
                    warnings.Add($"«{asset.Name}» requiere revisar el medio de origen. {error.Message}");
                }
            }

            VerifyOpen(guard);
            if (!await AdoptWithDialogAsync(result.Project, null, path, null, recoveredVersion: false,
                    expected: guard, imported: true)) return;
            if (warnings.Count > 0)
                await ShowPremiereWarningsAsync(warnings);
        }
        catch (Exception error)
        {
            ReportStatus("Error al importar XML de Premiere: " + error.Message);
        }
    }

    public async Task ExportPremiereXmlAsync()
    {
        try
        {
            var project = ProjectStore.Clone(CurrentProject);
            var projectPath = ResourceProjectPath;
            var file = await _ownerWindow.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Exportar XML para Premiere",
                SuggestedFileName = project.ActiveSequence?.Name ?? "Montaje",
                DefaultExtension = "xml",
                ShowOverwritePrompt = true,
                FileTypeChoices = [new FilePickerFileType("XML de intercambio (*.xml)") { Patterns = ["*.xml"] }]
            });
            if (file == null) return;
            var destination = file.TryGetLocalPath() ?? throw new IOException("Elige una carpeta local.");
            var result = await Task.Run(() =>
            {
                var output = PremiereXmlExport.Create(project, projectPath);
                var subtitlePath = output.Subtitles == null ? null : UnusedSubtitlePath(destination);
                var temporaryXml = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    output.Document.Save(temporaryXml);
                    if (subtitlePath != null)
                    {
                        using var subtitles = new StreamWriter(new FileStream(subtitlePath, FileMode.CreateNew));
                        subtitles.Write(output.Subtitles);
                    }
                    File.Move(temporaryXml, destination, overwrite: true);
                    return (Warnings: output.Warnings, Subtitles: subtitlePath);
                }
                finally { if (File.Exists(temporaryXml)) File.Delete(temporaryXml); }
            });
            ReportStatus(result.Subtitles == null ? "XML exportado para Premiere." :
                $"XML y subtítulos exportados. SRT: {Path.GetFileName(result.Subtitles)}");
            if (result.Warnings.Count > 0) await ShowPremiereWarningsAsync(result.Warnings, "Revisión de exportación");
        }
        catch (Exception error)
        {
            ReportStatus("Error al exportar el XML de Premiere: " + error.Message);
        }
    }

    private static string UnusedSubtitlePath(string destination)
    {
        var stem = Path.Combine(Path.GetDirectoryName(destination)!, Path.GetFileNameWithoutExtension(destination));
        var path = stem + ".srt";
        for (var suffix = 2; File.Exists(path); suffix++) path = stem + "." + suffix + ".srt";
        return path;
    }

    private async Task<int> ChoosePremiereSequenceAsync(IReadOnlyList<string> names)
    {
        var choices = new ListBox { ItemsSource = names, SelectedIndex = 0, MinHeight = 120, MaxHeight = 360 };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        var cancel = new Button { Content = "Cancelar", Classes = { "nle-btn" } };
        var open = new Button { Content = "Importar montaje", Classes = { "nle-accent" } };
        buttons.Children.Add(cancel);
        buttons.Children.Add(open);
        var dialog = new Window
        {
            Title = "Elegir montaje de Premiere", Width = 500, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel { Margin = new Thickness(18), Spacing = 12, Children = { choices, buttons } }
        };
        cancel.Click += (_, _) => dialog.Close();
        open.Click += (_, _) => dialog.Close((int?)choices.SelectedIndex);
        return await dialog.ShowDialog<int?>(_ownerWindow) ?? -1;
    }

    private Task ShowPremiereWarningsAsync(IReadOnlyList<string> warnings, string title = "Revisión de importación")
    {
        var list = new ItemsControl
        {
            ItemsSource = warnings.Select(warning => new TextBlock { Text = warning, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 8) }).ToArray()
        };
        var ok = new Button { Content = "Aceptar", HorizontalAlignment = HorizontalAlignment.Right, Classes = { "nle-accent" } };
        var dialog = new Window
        {
            Title = title, Width = 560, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel { Margin = new Thickness(18), Spacing = 14,
                Children = { new ScrollViewer { Content = list, MaxHeight = 360 }, ok } }
        };
        ok.Click += (_, _) => dialog.Close();
        return dialog.ShowDialog(_ownerWindow);
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Prometheus.Core.Model;
using Prometheus.Core.Storage;
using Prometheus.Core.Timeline;

namespace Prometheus.Client.Services;

public partial class ProjectController
{
    public async Task ImportFromEditorAsync()
    {
        try
        {
            var guard = BeginOpen();
            var files = await _ownerWindow.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Importar de otro editor",
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("Proyectos y montajes de Premiere (*.prproj, *.xml)")
                    { Patterns = ["*.prproj", "*.xml"] }]
            });
            if (files.Count == 0) return;
            var path = files[0].TryGetLocalPath() ?? throw new IOException("Selecciona un archivo local.");
            var document = await Task.Run<(IReadOnlyList<PremiereSequenceChoice> Choices, Func<IReadOnlyList<int>, PremiereXmlImport> Convert)>(() =>
            {
                if (string.Equals(Path.GetExtension(path), ".prproj", StringComparison.OrdinalIgnoreCase))
                {
                    var native = PremiereProjectDocument.Read(path);
                    return (native.ImportChoices, native.ConvertSequences);
                }
                var interchange = PremiereXmlDocument.Read(path);
                return (interchange.ImportChoices, interchange.ConvertSequences);
            });
            VerifyOpen(guard);
            var choices = document.Choices;
            var indexes = choices.Count == 1 ? [0] : await ChoosePremiereSequencesAsync(choices);
            if (indexes == null) return;
            VerifyOpen(guard);
            var multiple = indexes.Length > 1;
            if (!await ConfirmDiscardChangesAsync(multiple ? "importar montajes de Premiere" : "importar un montaje de Premiere")) return;
            guard = AfterOpenConsent(guard);

            ReportStatus(multiple ? "Importando montajes de Premiere…" : "Importando montaje de Premiere…");
            var result = await Task.Run(() => document.Convert(indexes));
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
            ReportStatus("Error al importar desde Premiere: " + error.Message);
        }
    }

    public async Task ExportToEditorAsync()
    {
        try
        {
            var project = ProjectStore.Clone(CurrentProject);
            var projectPath = ResourceProjectPath;
            var file = await _ownerWindow.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Exportar a otro editor",
                SuggestedFileName = project.ActiveSequence?.Name ?? "Montaje",
                DefaultExtension = "xml",
                ShowOverwritePrompt = true,
                FileTypeChoices =
                [
                    new FilePickerFileType("Premiere · XML de intercambio (*.xml)") { Patterns = ["*.xml"] },
                    new FilePickerFileType("Premiere Pro 24 · Proyecto (*.prproj)") { Patterns = ["*.prproj"] }
                ]
            });
            if (file == null) return;
            var destination = file.TryGetLocalPath() ?? throw new IOException("Elige una carpeta local.");
            var extension = Path.GetExtension(destination);
            var native = string.Equals(extension, ".prproj", StringComparison.OrdinalIgnoreCase);
            if (!native && !string.Equals(extension, ".xml", StringComparison.OrdinalIgnoreCase))
                throw new IOException("Elige un nombre que termine en .xml o .prproj.");
            var activeIndex = project.Sequences.IndexOf(project.ActiveSequence!);
            var indexes = project.Sequences.Count > 1
                ? await ChoosePremiereSequencesAsync(project.Sequences.Select(montage =>
                    new PremiereSequenceChoice(montage.Name, [])).ToArray(), activeIndex, separateXml: !native)
                : [activeIndex];
            if (indexes == null) return;
            var settings = await ChoosePremiereDeliveryAsync(project, indexes, native);
            if (settings == null) return;

            var result = await WritePremiereDeliveryAsync(project, projectPath, destination, indexes, settings);
            if (result == null) { ReportStatus("Exportación a Premiere cancelada."); return; }
            var status = native ? $"Proyecto de Premiere exportado con {indexes.Length} montaje(s)." :
                $"{result.Projects.Count} XML y {result.Subtitles.Count} SRT exportados para Premiere.";
            ReportStatus(status);
            if (result.Warnings.Count > 0)
                await ShowPremiereWarningsAsync(result.Warnings, "Revisión de exportación");
        }
        catch (Exception error)
        {
            ReportStatus("Error al exportar para Premiere: " + error.Message);
        }
    }

    private async Task<PremiereDeliveryOptions?> ChoosePremiereDeliveryAsync(Project project, IReadOnlyList<int> indexes, bool native)
    {
        var selected = indexes.Select(index => project.Sequences[index]).ToArray();
        var clips = PremiereDeliveryService.Clips(selected.SelectMany(sequence => sequence.Clips)).ToArray();
        var templates = project.Assets.Where(asset => asset.Source.Kind == "mgt").Select(asset => asset.Id).ToHashSet();
        var hasMgt = clips.Any(clip => templates.Contains(clip.AssetId));
        var hasTransitions = selected.Any(sequence => sequence.VideoTransitions.Count + sequence.AudioTransitions.Count > 0) ||
            clips.Any(clip => clip.NestedContent is { } nested && nested.VideoTransitions.Count + nested.AudioTransitions.Count > 0);
        var hasNested = clips.Any(NestedMediaOperations.IsNested);
        var hasSubtitles = !native && selected.Any(sequence => sequence.Tracks.Any(track => track.Role == "subtitle"));
        var mgt = new CheckBox { IsVisible = hasMgt, Content = "Renderizar MGT con transparencia (ProRes 4444)", IsChecked = hasMgt };
        var subtitles = new CheckBox { IsVisible = hasSubtitles, Content = "Guardar subtítulos SRT de cada montaje", IsChecked = hasSubtitles };
        var collect = new CheckBox { Content = "Copiar los medios de origen a la carpeta de entrega" };
        var transitions = new ComboBox { ItemsSource = new[]
            {
                "Conservar equivalentes y renderizar el resto", "Conservar solo las equivalentes",
                "Convertir todas en cortes", "Renderizar todas"
            }, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(transitions, "Transiciones");
        var transitionOptions = new StackPanel { IsVisible = hasTransitions, Spacing = 4,
            Children = { new TextBlock { Text = "Transiciones" }, transitions } };
        var nestedChoice = new ComboBox { ItemsSource = new[] { "Secuencias hijas editables", "Medios renderizados (ProRes 4444 o WAV)" },
            SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(nestedChoice, "Cápsulas anidadas");
        var nestedOptions = new StackPanel { IsVisible = hasNested, Spacing = 4,
            Children = { new TextBlock { Text = "Cápsulas anidadas" }, nestedChoice } };
        var cancel = new Button { Content = "Cancelar", Classes = { "nle-btn" } };
        var accept = new Button { Content = "Exportar", Classes = { "nle-accent" } };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8,
            Children = { cancel, accept } };
        var dialog = new Window { Title = "Entrega para Premiere", Width = 510, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel { Margin = new Thickness(18), Spacing = 10,
                Children = { transitionOptions, nestedOptions, mgt, subtitles, collect, buttons } } };
        cancel.Click += (_, _) => dialog.Close();
        accept.Click += (_, _) => dialog.Close(new PremiereDeliveryOptions(
            hasTransitions ? (PremiereTransitionDelivery)transitions.SelectedIndex : PremiereTransitionDelivery.Cuts,
            mgt.IsChecked == true, nestedChoice.SelectedIndex == 1, subtitles.IsChecked == true, collect.IsChecked == true));
        return await dialog.ShowDialog<PremiereDeliveryOptions?>(_ownerWindow);
    }

    private async Task<PremiereDeliveryResult?> WritePremiereDeliveryAsync(Project project, string? projectPath,
        string destination, IReadOnlyList<int> indexes, PremiereDeliveryOptions options)
    {
        ExportQueue.BeginInline(destination);
        try
        {
            await Prerender.PauseForExportAsync();
            Transport.Pause();
            using var cancellation = new CancellationTokenSource();
            var label = new TextBlock { Text = "Preparando archivos…", TextWrapping = TextWrapping.Wrap };
            var cancel = new Button { Content = "Cancelar", HorizontalAlignment = HorizontalAlignment.Right };
            var dialog = new Window { Title = "Preparando entrega para Premiere", Width = 440, SizeToContent = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Content = new StackPanel { Margin = new Thickness(18), Spacing = 12, Children = { label, cancel } } };
            var finished = false;
            PremiereDeliveryResult? result = null;
            Exception? failure = null;
            cancel.Click += (_, _) => cancellation.Cancel();
            dialog.Closing += (_, args) =>
            {
                if (finished) return;
                args.Cancel = true;
                cancellation.Cancel();
            };
            dialog.Opened += async (_, _) =>
            {
                try
                {
                    var progress = new Progress<string>(message => label.Text = message);
                    result = await Task.Run(() => PremiereDeliveryService.WriteAsync(project, projectPath, destination, indexes, options,
                        progress, cancellation.Token));
                }
                catch (OperationCanceledException) { }
                catch (Exception error) { failure = error; }
                finally { finished = true; dialog.Close(); }
            };
            await dialog.ShowDialog(_ownerWindow);
            if (failure != null) throw new InvalidOperationException(failure.Message, failure);
            return result;
        }
        finally { ExportQueue.EndInline(); }
    }


    private Task<int[]?> ChoosePremiereSequencesAsync(IReadOnlyList<PremiereSequenceChoice> sequences, int? activeExport = null, bool separateXml = false)
    {
        var exporting = activeExport.HasValue;
        var choices = new StackPanel { Spacing = 6 };
        var hasChildren = sequences.Any(sequence => sequence.UsedBy.Count > 0);
        var hasRoots = sequences.Any(sequence => sequence.UsedBy.Count == 0);
        var checks = sequences.Select((sequence, index) =>
        {
            var heading = new TextBlock { Text = sequence.Name, TextWrapping = TextWrapping.Wrap };
            var isChild = sequence.UsedBy.Count > 0;
            var detail = new TextBlock { Text = isChild ? "Usada en " + string.Join(", ", sequence.UsedBy) :
                "Montaje recomendado", Opacity = .72, TextWrapping = TextWrapping.Wrap, FontSize = 11 };
            var check = new CheckBox
            {
                Content = hasChildren ? new StackPanel { Spacing = 2, Children = { heading, detail } } : heading,
                IsChecked = exporting ? index == activeExport : hasChildren && hasRoots ? !isChild : index == 0
            };
            AutomationProperties.SetName(check, sequence.Name);
            return check;
        }).ToArray();
        var all = new Button { Content = "Seleccionar todas", Classes = { "nle-btn" } };
        var clear = new Button { Content = "Limpiar selección", Classes = { "nle-btn" } };
        var cancel = new Button { Content = "Cancelar", Classes = { "nle-btn" } };
        var open = new Button { Classes = { "nle-accent" } };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { all, clear } };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8, Children = { cancel, open } };
        var dialog = new Window
        {
            Title = exporting ? "Elegir montajes para Premiere" : "Elegir secuencias de Premiere", Width = 560, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel { Margin = new Thickness(18), Spacing = 12, Children =
            {
                new TextBlock { Text = exporting ? separateXml ? "Se guardará un XML por montaje elegido." :
                    "Los montajes elegidos se guardarán en un solo proyecto. Sus cápsulas se incluirán como secuencias hijas." :
                    "Marca las secuencias que quieres abrir como montajes. Los anidados se importan dentro de su montaje.",
                    TextWrapping = TextWrapping.Wrap, IsVisible = exporting || hasChildren },
                actions, new ScrollViewer { Content = choices, MaxHeight = 360 }, buttons
            } }
        };
        var selectedCount = checks.Count(check => check.IsChecked == true);
        foreach (var check in checks)
        {
            choices.Children.Add(check);
            check.IsCheckedChanged += (_, _) =>
            {
                selectedCount += check.IsChecked == true ? 1 : -1;
                UpdateSelection();
            };
        }
        all.Click += (_, _) => SetAll(true);
        clear.Click += (_, _) => SetAll(false);
        cancel.Click += (_, _) => dialog.Close();
        open.Click += (_, _) => dialog.Close(Enumerable.Range(0, checks.Length).Where(index => checks[index].IsChecked == true).ToArray());
        UpdateSelection();
        return dialog.ShowDialog<int[]?>(_ownerWindow);

        void SetAll(bool selected)
        {
            foreach (var check in checks) check.IsChecked = selected;
        }

        void UpdateSelection()
        {
            all.IsEnabled = selectedCount < checks.Length;
            clear.IsEnabled = open.IsEnabled = selectedCount > 0;
            var action = exporting ? "Exportar" : "Importar";
            open.Content = selectedCount <= 1 ? $"{action} montaje" : $"{action} {selectedCount} montajes";
        }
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

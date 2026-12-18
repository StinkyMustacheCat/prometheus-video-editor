using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Prometheus.Core.Model;
using Prometheus.Core.Timeline;

namespace Prometheus.Client.Services;

public partial class ProjectController
{
    internal async Task<Asset?> ImportLocalAsync(string path, string description, string? folderId = null,
        Action<Project, Asset>? place = null, Func<Asset, bool>? accepts = null, Func<Asset, Task<bool>>? prepare = null)
    {
        var projectId = CurrentProject.Id;
        var sequenceId = CurrentProject.ActiveSequence?.Id;
        var resourcePath = ResourceProjectPath;
        var existing = MediaPoolOperations.FindFile(CurrentProject, path, resourcePath);
        var incoming = existing ?? await LocalMediaService.ProbeAsync(path);
        if (!IsImportTarget() || accepts?.Invoke(incoming) == false) return null;
        if (existing != null && place == null) return existing;
        if (prepare != null && (!await prepare(incoming) || !IsImportTarget())) return null;

        var canvas = existing == null ? SourceCanvas.Read(incoming) : null;
        var adapt = canvas is { } format && await OfferImportCanvasAsync(format, incoming.Id);
        if (!IsImportTarget()) return null;

        Asset? imported = null;
        UndoRedo.Commit(project =>
        {
            imported = MediaPoolOperations.FindFile(project, path, resourcePath);
            if (imported == null)
            {
                ApplyImportCanvas(project, incoming.Id, canvas, adapt);
                incoming.FolderId = folderId;
                project.Assets.Add(incoming);
                imported = incoming;
            }
            place?.Invoke(project, imported);
        }, description);
        return imported;

        bool IsImportTarget() => CurrentProject.Id == projectId && CurrentProject.ActiveSequence?.Id == sequenceId &&
            ResourceProjectPath == resourcePath && !Prerender.ManualEditLocked;
    }

    internal async Task<bool> OfferImportCanvasAsync(SourceCanvas format, string assetId)
    {
        if (ProjectHistory.IsMcpOrigin || Prerender.ManualEditLocked || !OwnerWindow.IsVisible ||
            CurrentProject.ActiveSequence is not { } sequence ||
            !SourceCanvas.IsFirstVideo(CurrentProject, sequence, assetId) || format.Matches(sequence))
            return false;

        var keep = new Button { Content = "Conservar lienzo", IsCancel = true };
        var adapt = new Button { Content = "Adaptar lienzo", IsDefault = true };
        var body = new StackPanel
        {
            Spacing = 12, Margin = new Thickness(18),
            Children =
            {
                new TextBlock
                {
                    Text = $"El primer vídeo tiene {format.Width} × {format.Height} a {format.Fps.Seconds:0.###} fps. " +
                        $"El lienzo actual tiene {sequence.Width} × {sequence.Height} a {sequence.Fps.Seconds:0.###} fps.",
                    TextWrapping = TextWrapping.Wrap
                },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right,
                    Children = { keep, adapt }
                }
            }
        };
        var dialog = new Window { Title = "¿Adaptar el lienzo al primer vídeo?", Width = 410,
            SizeToContent = SizeToContent.Height, CanResize = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = body };
        keep.Click += (_, _) => dialog.Close(false);
        adapt.Click += (_, _) => dialog.Close(true);
        return await dialog.ShowDialog<bool>(OwnerWindow);
    }

    internal static void ApplyImportCanvas(Project project, string assetId, SourceCanvas? source, bool adapt)
    {
        if (source is not { } format || project.ActiveSequence is not { } sequence ||
            !SourceCanvas.IsFirstVideo(project, sequence, assetId)) return;
        if (adapt) format.Apply(sequence);
        else sequence.InitialVideoCanvasDecided = true;
    }
}

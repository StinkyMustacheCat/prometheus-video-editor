using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Prometheus.Client.Services;
using Prometheus.Core.Model;
using Prometheus.Core.Timeline;

namespace Prometheus.Client.Panels;

public partial class MonitorPanelView
{
    private IPointer? _textPointer;
    private Point _textStart;
    private double _textTime;
    private string? _textProjectId;
    private string? _textSequenceId;
    private sealed record TitleEntry(string ProjectId, string SequenceId, double Time,
        TitleBox? NewBox, string? ClipId, string? RootId, string? AssetId, string OriginalText, Point Center, double Width);
    private TitleEntry? _titleEntry;
    private bool TextToolEnabled => ProjectController.Instance?.TextToolEnabled == true;

    private void SetupTextPlacement()
    {
        if (ProjectController.Instance is { } controller)
        {
            controller.TextToolChanged += () =>
            {
                if (!_attached) return;
                CancelTextPlacement();
                if (!TextToolEnabled) FinishTitleEntry(apply: true);
                CancelGizmoGesture();
                UpdateChromaPickState();
                UpdateGizmo();
                if (TextToolEnabled)
                    controller.ReportStatus("Texto · haz clic sobre un título para editarlo o en un espacio libre para crear");
            };
            controller.TitleEditRequested += clipId =>
            {
                if (!_attached || !TextToolEnabled) return;
                var project = controller.CurrentProject;
                var time = _transport?.PositionSeconds ?? _requestedTime;
                var layer = SubtitleRenderPlan.At(project, time, "video").LastOrDefault(l => l.Clip.Id == clipId);
                if (layer != null && SubtitleRenderPlan.Asset(project, layer.Clip)?.TextOverlay is { Kind: "title" } text)
                    BeginTitleEntry(controller, layer, text, time);
            };
            controller.StateChanged += () =>
            {
                if (_titleEntry is { } entry && (entry.ProjectId != controller.CurrentProject.Id ||
                    entry.SequenceId != controller.CurrentProject.ActiveSequenceId)) FinishTitleEntry(apply: false);
            };
        }
        TitleEntryBox.AddHandler(KeyDownEvent, OnTitleEntryKeyDown, RoutingStrategies.Tunnel);
        TitleEntryBox.LostFocus += (_, _) => FinishTitleEntry(apply: true);
        SequenceFrame.SizeChanged += (_, _) => PositionTitleEntry();
        ViewportHost.AddHandler(PointerPressedEvent, BeginTextPlacement, RoutingStrategies.Tunnel);
        ViewportHost.PointerMoved += UpdateTextPlacement;
        ViewportHost.PointerReleased += EndTextPlacement;
        ViewportHost.PointerCaptureLost += (_, args) =>
        {
            if (_textPointer == args.Pointer) CancelTextPlacement();
        };
    }

    private void BeginTextPlacement(object? sender, PointerPressedEventArgs e)
    {
        if (!TextToolEnabled || ChromaColorPicker.IsPending || !e.GetCurrentPoint(ViewportHost).Properties.IsLeftButtonPressed)
            return;
        if (e.Source is Visual source && (source == TitleEntryBox || TitleEntryBox.IsVisualAncestorOf(source))) return;
        e.Handled = true;
        var controller = ProjectController.Instance;
        if (e.ClickCount > 1 || controller?.CurrentProject.ActiveSequence is not { } sequence ||
            !TextCanvasPoint(e, out var point, clamp: false)) return;
        _transport?.Pause();
        _textTime = _transport?.PositionSeconds ?? 0;
        FinishTitleEntry(apply: true);
        var hit = HitTitle(controller.CurrentProject, sequence, point, _textTime);
        if (hit is { } existing)
        {
            BeginTitleEntry(controller, existing.Layer, existing.Text, _textTime);
            return;
        }
        ViewportHost.Focus();
        _textProjectId = controller.CurrentProject.Id;
        _textSequenceId = sequence.Id;
        _textPointer = e.Pointer;
        _textStart = point;
        e.Pointer.Capture(ViewportHost);
    }

    private bool TextCanvasPoint(PointerEventArgs e, out Point result, bool clamp)
    {
        result = default;
        if (!double.IsFinite(SequenceFrame.Width) || !double.IsFinite(SequenceFrame.Height) ||
            SequenceFrame.Width <= 0 || SequenceFrame.Height <= 0) return false;
        var at = e.GetPosition(SequenceFrame);
        var x = at.X / SequenceFrame.Width;
        var y = at.Y / SequenceFrame.Height;
        if (!clamp && (x is < 0 or > 1 || y is < 0 or > 1)) return false;
        result = new Point(Math.Clamp(x, 0, 1), Math.Clamp(y, 0, 1));
        return true;
    }

    private Rect TextDraftRect(Point end) => new(
        Math.Min(_textStart.X, end.X), Math.Min(_textStart.Y, end.Y),
        Math.Abs(_textStart.X - end.X), Math.Abs(_textStart.Y - end.Y));

    private bool IsTextDrag(Rect box) =>
        box.Width * SequenceFrame.Width >= 6 && box.Height * SequenceFrame.Height >= 6;

    private void UpdateTextPlacement(object? sender, PointerEventArgs e)
    {
        if (e.Pointer != _textPointer || !TextCanvasPoint(e, out var point, clamp: true)) return;
        var box = TextDraftRect(point);
        TextDraftRectangle.IsVisible = IsTextDrag(box);
        Canvas.SetLeft(TextDraftRectangle, box.X * SequenceFrame.Width);
        Canvas.SetTop(TextDraftRectangle, box.Y * SequenceFrame.Height);
        TextDraftRectangle.Width = box.Width * SequenceFrame.Width;
        TextDraftRectangle.Height = box.Height * SequenceFrame.Height;
        e.Handled = true;
    }

    private void EndTextPlacement(object? sender, PointerReleasedEventArgs e)
    {
        if (e.Pointer != _textPointer || e.InitialPressMouseButton != MouseButton.Left) return;
        e.Handled = true;
        var controller = ProjectController.Instance;
        if (TextToolEnabled && controller != null && controller.CurrentProject.Id == _textProjectId &&
            controller.CurrentProject.ActiveSequenceId == _textSequenceId &&
            TextCanvasPoint(e, out var point, clamp: true))
        {
            var box = TextDraftRect(point);
            var placement = IsTextDrag(box) ? new TitleBox(box.Center.X, box.Center.Y, box.Width, box.Height)
                : new TitleBox(_textStart.X, _textStart.Y, 0.48);
            CancelTextPlacement();
            ShowTitleEntry(new TitleEntry(controller.CurrentProject.Id, _textSequenceId!, _textTime, placement,
                null, null, null, "Nuevo texto", new Point(placement.CenterX, placement.CenterY), placement.Width));
        }
        else CancelTextPlacement();
    }

    private void CancelTextPlacement()
    {
        var pointer = _textPointer;
        _textPointer = null;
        TextDraftRectangle.IsVisible = false;
        if (pointer?.Captured == ViewportHost) pointer.Capture(null);
    }

    private static (NestedRenderLayer Layer, TextOverlay Text)? HitTitle(Project project, Sequence sequence, Point point, double time)
    {
        foreach (var layer in SubtitleRenderPlan.At(project, time, "video").Reverse())
        {
            if (SubtitleRenderPlan.Asset(project, layer.Clip)?.TextOverlay is not { Kind: "title" } text) continue;
            var mapped = (X: point.X * sequence.Width, Y: point.Y * sequence.Height);
            var inside = true;
            foreach (var (clip, at) in layer.Containers.Zip(layer.ContainerTimelineSeconds)
                         .Append((layer.Clip, layer.LocalTimelineSeconds)))
            {
                var state = DynamicMotionEffect.Evaluate(clip, at);
                var rect = PreviewGeometry.PlaceLayer(sequence.Width, sequence.Height, sequence.Width, sequence.Height, state);
                var local = PreviewGeometry.MapDisplayPointToSource(rect, state, mapped.X, mapped.Y);
                if (local == null || state.Opacity <= 0) { inside = false; break; }
                mapped = (local.Value.X * sequence.Width, local.Value.Y * sequence.Height);
            }
            if (inside && TextMediaService.Bounds(text, sequence.Width, sequence.Height).Contains((float)mapped.X, (float)mapped.Y))
                return (layer, text);
        }
        return null;
    }

    private void BeginTitleEntry(ProjectController controller, NestedRenderLayer layer, TextOverlay text, double time)
    {
        if (controller.CurrentProject.ActiveSequence is not { } sequence) return;
        var root = layer.Containers.FirstOrDefault();
        if (layer.Track.Locked || root != null && sequence.Tracks.Any(track => track.Id == root.TrackId && track.Locked))
        {
            controller.ReportStatus("Desbloquea la pista para editar el título.");
            return;
        }
        FinishTitleEntry(apply: true);
        _transport?.Pause();
        var center = (X: text.PositionX * sequence.Width, Y: text.PositionY * sequence.Height);
        foreach (var (clip, at) in layer.Containers.Zip(layer.ContainerTimelineSeconds)
                     .Append((layer.Clip, layer.LocalTimelineSeconds)).Reverse())
        {
            var state = DynamicMotionEffect.Evaluate(clip, at);
            var rect = PreviewGeometry.PlaceLayer(sequence.Width, sequence.Height, sequence.Width, sequence.Height, state);
            var displayed = PreviewGeometry.RotateLayerPoint(rect, state,
                state.FlipX ? 1 - center.X / sequence.Width : center.X / sequence.Width,
                state.FlipY ? 1 - center.Y / sequence.Height : center.Y / sequence.Height);
            center = displayed;
        }
        controller.SetSelectedClip(layer.Clip.Id, root?.Id);
        ShowTitleEntry(new TitleEntry(controller.CurrentProject.Id, sequence.Id, time, null,
            layer.Clip.Id, root?.Id, layer.Clip.AssetId, text.Content,
            new Point(center.X / sequence.Width, center.Y / sequence.Height), text.WrapWidth));
    }

    private void ShowTitleEntry(TitleEntry entry)
    {
        _titleEntry = entry;
        TitleEntryBox.Text = entry.OriginalText;
        TitleEntryBox.IsVisible = true;
        PositionTitleEntry();
        TitleEntryBox.Focus();
        if (entry.NewBox != null) TitleEntryBox.SelectAll();
        else TitleEntryBox.CaretIndex = entry.OriginalText.Length;
        ProjectController.Instance?.ReportStatus("Editar texto · Ctrl+Enter aplica · Esc cancela");
    }

    private void PositionTitleEntry()
    {
        if (_titleEntry is not { } entry) return;
        var width = SequenceFrame.Width;
        var height = SequenceFrame.Height;
        if (!double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0) return;
        TitleEntryBox.Width = Math.Min(width, Math.Max(135, width * Math.Min(0.85, entry.Width)));
        TitleEntryBox.MaxHeight = Math.Max(24, height * 0.7);
        Canvas.SetLeft(TitleEntryBox, Math.Clamp(entry.Center.X * width - TitleEntryBox.Width / 2, 0, width - TitleEntryBox.Width));
        Canvas.SetTop(TitleEntryBox, Math.Clamp(entry.Center.Y * height - 19, 0, Math.Max(0, height - 48)));
    }

    private void OnTitleEntryKeyDown(object? sender, KeyEventArgs e)
    {
        if (_titleEntry == null) return;
        if (e.Key != Key.Escape && !(e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.Control)) return;
        FinishTitleEntry(apply: e.Key != Key.Escape);
        ViewportHost.Focus();
        e.Handled = true;
    }

    private void FinishTitleEntry(bool apply)
    {
        if (_titleEntry is not { } entry) return;
        _titleEntry = null;
        var content = TitleEntryBox.Text?.Trim() ?? "";
        TitleEntryBox.IsVisible = false;
        var controller = ProjectController.Instance;
        if (!apply || controller == null || entry.ProjectId != controller.CurrentProject.Id ||
            entry.SequenceId != controller.CurrentProject.ActiveSequenceId) return;
        if (content.Length == 0)
        {
            controller.ReportStatus("El título necesita texto.");
            return;
        }
        if (entry.NewBox is { } newBox) controller.CreateTitle(newBox, entry.Time, content);
        else if (content != entry.OriginalText)
        {
            try
            {
                controller.UndoRedo.Commit(project =>
                {
                    var location = ProjectClipLookup.Find(project, entry.ClipId, entry.Time, entry.RootId);
                    if (location?.Track.Locked != false || location.Clip.AssetId != entry.AssetId)
                        throw new InvalidOperationException("El título ya no está disponible para editar.");
                    var text = project.Assets.FirstOrDefault(asset => asset.Id == entry.AssetId)?.TextOverlay
                        ?? throw new InvalidOperationException("El título ya no está disponible para editar.");
                    GeneratedText.UpdateClip(project, location.Clip, GeneratedText.WithContent(text, content));
                }, "Editar texto en previsualización");
                controller.ReportStatus("Título actualizado");
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException)
            {
                controller.ReportStatus(error.Message);
            }
        }
    }
}

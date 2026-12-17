using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Prometheus.Client.Services;
using Prometheus.Client.Panels;

namespace Prometheus.Client.Mcp;

internal static class McpEditorService
{
    public static readonly string[] ActionIds =
    [
        "transport.play", "transport.pause", "transport.toggle",
        "playhead.seek", "playhead.step_frames", "playhead.step_seconds",
        "playhead.start", "playhead.end", "playhead.boundary.next", "playhead.boundary.previous",
        "playhead.marker.next", "playhead.marker.previous", "selection.by_id", "selection.clear", "selection.at_playhead",
        "state.current_time", "state.selected_clip", "state.active_sequence",
        "selection.set", "transport.set_loop", "transport.set_speed", "preview.status", "preview.set"
    ];

    internal static string[] SelectedIds(ProjectController controller)
    {
        var timeline = PanelRegistry.GetExistingPanelContent("timeline") as TimelinePanelView;
        return controller.SelectedNestedRootId != null || timeline?.AutomationSelection.Count is null or 0
            ? controller.SelectedClipId is { } id ? [id] : []
            : timeline.AutomationSelection.ToArray();
    }

    internal static object Preview(ProjectController controller) => new
    {
        quality_index = PreviewUserSettings.QualityIndex, refresh_index = PreviewUserSettings.RefreshIndex,
        quality_options = PreviewUserSettings.QualityLabels, refresh_rates = PreviewUserSettings.RefreshRates,
        speed = controller.Transport.PreviewSpeed, loop = controller.Transport.LoopEnabled
    };

    public static object Action(ProjectController controller, JsonElement args)
    {
        var id = McpJson.String(args, "id") ?? throw new ArgumentException("Falta id");
        var transport = controller.Transport;
        switch (id)
        {
            case "transport.play": if (!transport.IsPlaying) transport.TogglePlayback(); break;
            case "transport.pause": transport.Pause(); break;
            case "transport.toggle": transport.TogglePlayback(); break;
            case "transport.set_loop": transport.LoopEnabled = McpJson.Bool(args, "enabled"); return Preview(controller);
            case "transport.set_speed":
                var speed = McpJson.Number(args, "speed");
                if (!double.IsFinite(speed) || speed is < .5 or > 3) throw new ArgumentException("speed debe estar entre .5 y 3.");
                transport.SetPreviewSpeed(speed);
                return Preview(controller);
            case "preview.status": return Preview(controller);
            case "preview.set":
                var quality = McpJson.Int(args, "quality_index", PreviewUserSettings.QualityIndex);
                var refresh = McpJson.Int(args, "refresh_index", PreviewUserSettings.RefreshIndex);
                if (quality < 0 || quality >= PreviewUserSettings.QualityLabels.Count ||
                    refresh < 0 || refresh >= PreviewUserSettings.RefreshRates.Count)
                    throw new ArgumentException("Calidad o refresco de previsualización fuera de rango.");
                PreviewUserSettings.Set(quality, refresh);
                controller.RecordAction("Ajustar previsualización");
                return Preview(controller);
            case "playhead.seek": transport.Seek(McpJson.Number(args, "seconds")); break;
            case "playhead.step_frames": transport.StepFrames((int)McpJson.Number(args, "frames")); break;
            case "playhead.step_seconds":
                transport.Pause(); transport.Seek(transport.PositionSeconds + McpJson.Number(args, "seconds")); break;
            case "playhead.start": transport.GoToStart(); break;
            case "playhead.end": transport.GoToEnd(); break;
            case "playhead.boundary.next":
            case "playhead.boundary.previous":
                var clips = controller.CurrentProject.ActiveSequence?.Clips;
                SeekBoundary(clips?.SelectMany(c => new[] { c.TimelineStart.Seconds, c.EndSeconds }) ?? [],
                    id.EndsWith(".next", StringComparison.Ordinal));
                break;
            case "playhead.marker.next":
            case "playhead.marker.previous":
                SeekBoundary(controller.CurrentProject.ActiveSequence?.Markers.Select(marker => marker.Time.Seconds) ?? [],
                    id.EndsWith(".next", StringComparison.Ordinal));
                break;
            case "selection.at_playhead":
                var sequence = controller.CurrentProject.ActiveSequence;
                var at = transport.PositionSeconds;
                var selected = sequence?.Clips.Where(c => c.Enabled && c.TimelineStart.Seconds <= at && c.EndSeconds > at)
                    .OrderByDescending(c => sequence.Tracks.FirstOrDefault(t => t.Id == c.TrackId)?.Kind == "video")
                    .ThenByDescending(c => sequence.Tracks.FirstOrDefault(t => t.Id == c.TrackId)?.Order ?? 0).FirstOrDefault();
                Select(selected == null ? [] : [selected.Id]);
                break;
            case "selection.clip.by_id":
            case "selection.by_id":
                var clipId = McpJson.String(args, "clip_id") ?? throw new ArgumentException("Falta clip_id");
                if (!controller.CurrentProject.ActiveSequence!.Clips.Any(c => c.Id == clipId))
                    throw new ArgumentException("Clip no encontrado en el montaje activo");
                Select([clipId]); break;
            case "selection.set":
                var ids = McpMediaManagement.ReadIds(args, "clip_ids");
                if (ids.Any(clip => controller.CurrentProject.ActiveSequence?.Clips.All(item => item.Id != clip) != false))
                    throw new ArgumentException("Medio no encontrado en el montaje activo.");
                Select(ids);
                break;
            case "selection.clear": Select([]); break;
            case "state.current_time": break;
            case "state.selected_clip": break;
            case "state.active_sequence": break;
            default: throw new ArgumentException("editor_action no disponible: " + id);
        }
        return new { action = id, playhead_seconds = transport.PositionSeconds,
            is_playing = transport.IsPlaying, selected_clip_id = controller.SelectedClipId, selected_clip_ids = SelectedIds(controller),
            active_sequence_id = controller.CurrentProject.ActiveSequenceId,
            revision = controller.CurrentProject.Revision };

        void Select(string[] ids)
        {
            if (PanelRegistry.GetOrCreatePanelContent("timeline") is TimelinePanelView timeline) timeline.SelectForAutomation(ids);
            else controller.SetSelectedClip(ids.FirstOrDefault());
        }

        void SeekBoundary(IEnumerable<double> positions, bool forward)
        {
            var current = transport.PositionSeconds;
            var target = forward
                ? positions.Where(time => time > current + 1e-6).DefaultIfEmpty(current).Min()
                : positions.Where(time => time < current - 1e-6).DefaultIfEmpty(current).Max();
            transport.Seek(target);
        }
    }

    public static async Task<object> HistoryAsync(ProjectController controller, JsonElement args, CancellationToken token)
    {
        var operation = McpJson.String(args, "operation") ?? throw new ArgumentException("Falta operation");
        var offset = Math.Max(0, McpJson.Int(args, "offset", 0));
        var limit = Math.Clamp(McpJson.Int(args, "limit", 100), 1, 500);
        if (operation == "list")
        {
            var (total, entries) = await controller.ReadHistoryAsync(offset, limit, token);
            return new { total, offset, limit, entries };
        }
        if (operation == "notifications")
            return new { total = controller.Notifications.Entries.Count, unread = controller.Notifications.HasUnread,
                entries = controller.Notifications.Entries.Skip(offset).Take(limit)
                    .Select(notice => new { notice.Key, notice.At, notice.Title, notice.Message, notice.Count }).ToArray() };
        var prior = controller.CurrentProject.Revision;
        var changed = operation switch
        {
            "undo" => controller.UndoRedo.Undo(),
            "redo" => controller.UndoRedo.Redo(),
            _ => throw new ArgumentException("operation debe ser undo o redo")
        };
        return new { operation, changed, prior_revision = prior,
            new_revision = controller.CurrentProject.Revision,
            can_undo = controller.UndoRedo.CanUndo, can_redo = controller.UndoRedo.CanRedo };
    }
}

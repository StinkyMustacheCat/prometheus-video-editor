using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Prometheus.Client.Services;
using Prometheus.Core.Model;
using Prometheus.Core.Primitives;
using Prometheus.Core.Timeline;

namespace Prometheus.Client.Mcp;

internal sealed partial class McpChangeService
{
    private static ActionSpec[] CoverageActions =>
    [
        new("clip.ripple_delete", ["clip_ids"], ["sequence_id"]),
        new("gap.close_all", [], ["sequence_id"]),
        new("gap.set_trim_scope", ["all_tracks"], ["sequence_id"]),
        new("clip.cut_selection", ["clip_ids", "at_seconds"], ["sequence_id"]),
        new("clip.trim_area", ["at_seconds", "to_seconds"], ["sequence_id"]),
        new("clip.unlink_selection", ["clip_ids"], ["sequence_id"]),
        new("clip.apply_attributes", ["clip_id", "clip_ids"], ["sequence_id"]),
        new("clip.reset_attributes", ["clip_ids"], ["sequence_id"]),
        new("clip.copy_to_sequence", ["clip_ids", "destination_sequence_id", "at_seconds"], ["sequence_id"]),
        new("clip.move_to_sequence", ["clip_ids", "destination_sequence_id"], ["sequence_id"]),
        new("track.move_contents", ["track_id", "destination_track_id"], ["sequence_id"]),
        new("track.set_solo", ["track_id", "enabled"], ["sequence_id"]),
        new("sequence.set_master_gain", ["gain_db"], ["sequence_id"]),
        new("clip.set_audio_routing", ["clip_id"], ["sequence_id", "left", "right", "mute_left", "mute_right", "reset"]),
        new("clip.separate_audio_outputs", ["clip_id"], ["sequence_id", "result"]),
        new("clip.add_audio_channel", ["clip_id", "channel"], ["sequence_id", "result"]),
        new("marker.set_color", ["marker_id", "color_argb"], ["sequence_id"]),
        new("clip.set_label", ["clip_ids", "label_id"], ["sequence_id"]),
        new("media.set_label", ["asset_id", "label_id"], []),
        new("media.remove", ["asset_id"], []),
        new("folder.delete", ["folder_id"], []),
        new("media.create_solid", ["color"], ["sequence_id", "result"]),
        new("media.set_solid", ["asset_id", "color"], []),
        new("placeholder.fill_local", ["clip_id", "resource_path"], ["sequence_id", "source_in_seconds", "result"]),
        new("placeholder.fill_url", ["clip_id", "url"], ["sequence_id", "source_in_seconds"]),
        new("nested.set_child_properties", ["clip_id", "other_clip_id"], ["sequence_id", "name", "enabled", "gain_db", "balance"]),
        new("nested.set_transition", ["clip_id", "left_clip_id", "right_clip_id"], ["sequence_id", "catalog_id", "duration_frames", "repeat_edge_frames"]),
        new("mask.move", ["clip_id", "mask_id", "index"], ["sequence_id"]),
        new("mask.set_shape", ["clip_id", "mask_id", "shape"], ["sequence_id"]),
        new("mask.set_shape_keyframe", ["clip_id", "mask_id", "source_seconds", "shape"], ["sequence_id"]),
        new("mask.remove_shape_keyframe", ["clip_id", "mask_id", "source_seconds"], ["sequence_id"]),
        new("subtitle.detach_audio", ["clip_id"], ["sequence_id"]),
        new("transcript.set_word_timing", ["document_id", "word_id", "start_seconds", "end_seconds"], ["sequence_id", "text"]),
        new("mgt.import_transition", ["resource_path"], ["result"])
    ];

    private static object? ExecuteCoverage(Project project, JsonElement action, string op, Dictionary<string, string> refs,
        PreparedChanges? prepared, List<string> webJobs, string? resourceProjectPath)
    {
        var sequence = Sequence(project, action, refs);
        var previous = project.ActiveSequenceId;
        project.ActiveSequenceId = sequence.Id;
        try
        {
            return CoverageEdit(project, sequence, action, op, refs, prepared, webJobs, resourceProjectPath);
        }
        finally { project.ActiveSequenceId = previous; }
    }

    private static object? CoverageEdit(Project p, Sequence s, JsonElement a, string op,
        Dictionary<string, string> refs, PreparedChanges? prepared, List<string> webJobs, string? resourceProjectPath)
    {
        switch (op)
        {
            case "clip.ripple_delete":
                var deleted = Selection(s, a, refs);
                var priorIds = s.Clips.Select(clip => clip.Id).ToArray();
                CollisionEngine.RippleDeleteClips(s, deleted.Select(clip => clip.Id));
                return new { removed_clip_ids = priorIds.Except(s.Clips.Select(clip => clip.Id)).ToArray() };
            case "gap.close_all":
                var outcome = CollisionEngine.CloseAllGapsDetailed(s);
                return new { closed = outcome.Closed, blocked = outcome.Blocked.Length,
                    blocked_gaps = outcome.Blocked.Select(gap => new
                        { start_seconds = gap.StartSeconds, end_seconds = gap.EndSeconds, reason = gap.Reason }).ToArray() };
            case "gap.set_trim_scope": s.CloseGapAllTracks = a.GetProperty("all_tracks").GetBoolean(); break;
            case "clip.cut_selection":
                var at = Time(a, "at_seconds");
                var cuts = Selection(s, a, refs);
                var pieces = new List<string>();
                foreach (var clip in cuts.Where(clip => at > clip.TimelineStart.Seconds && at < clip.EndSeconds))
                    pieces.AddRange(CollisionEngine.SplitLinkedClips(s, clip.Id, at).Select(piece => piece.Id));
                return new { new_clip_ids = pieces };
            case "clip.trim_area":
                var from = Time(a, "at_seconds");
                var to = Time(a, "to_seconds");
                if (to <= from) throw new ArgumentException("to_seconds debe estar después de at_seconds.");
                return new { changed = CollisionEngine.RangeTrim(s, from, to) };
            case "clip.unlink_selection":
                var selected = Selection(s, a, refs).Select(clip => clip.Id).ToHashSet();
                foreach (var group in s.LinkGroups) group.ClipIds.RemoveAll(selected.Contains);
                s.LinkGroups.RemoveAll(group => group.ClipIds.Count < 2);
                break;
            case "clip.apply_attributes":
            case "clip.reset_attributes":
                var source = op == "clip.apply_attributes" ? Clip(s, a, refs) : null;
                foreach (var target in Selection(s, a, refs).Where(clip => clip != source))
                    ClipAttributes.Apply(target, source);
                break;
            case "clip.copy_to_sequence":
            case "clip.move_to_sequence":
                var destinationId = Required(a, "destination_sequence_id", refs);
                var destination = p.Sequences.SingleOrDefault(item => item.Id == destinationId && item != s)
                    ?? throw new ArgumentException("Indica otro montaje existente.");
                var ids = Selection(s, a, refs, editable: op == "clip.move_to_sequence").Select(clip => clip.Id);
                var transferred = op == "clip.move_to_sequence" ? SequenceTransfer.Move(s, destination, ids) :
                    SequenceTransfer.Copy(s, destination, ids, Time(a, "at_seconds"));
                return new { clip_ids = transferred, sequence_id = destination.Id };
            case "track.move_contents":
                var moving = Track(s, a, refs);
                var destinationTrack = Required(a, "destination_track_id", refs);
                return new { moved = TrackOperations.MoveContents(s, moving.Id, destinationTrack) };
            case "track.set_solo":
                var audio = Track(s, a, refs);
                if (audio.Kind != "audio") throw new ArgumentException("Solo se aplica a una pista de audio.");
                audio.Solo = a.GetProperty("enabled").GetBoolean(); break;
            case "sequence.set_master_gain": s.MasterGainDb = Bounded(a, "gain_db", -60, 12); break;
            case "clip.set_audio_routing": SetRouting(p, s, a, refs); break;
            case "clip.separate_audio_outputs":
            case "clip.add_audio_channel":
                var audioId = Required(a, "clip_id", refs);
                var companion = op == "clip.separate_audio_outputs" ? AudioChannelOperations.SeparateOutputs(p, audioId) :
                    AudioChannelOperations.AddSourceChannel(p, audioId, a.GetProperty("channel").GetInt32());
                Alias(a, refs, companion.Id);
                return new { clip_id = companion.Id, track_id = companion.TrackId };
            case "marker.set_color":
                var markerId = Required(a, "marker_id", refs);
                s.Markers.Single(marker => marker.Id == markerId).ColorArgb = a.GetProperty("color_argb").GetUInt32();
                break;
            case "clip.set_label":
                var label = Label(a);
                foreach (var clip in Selection(s, a, refs)) clip.LabelId = label;
                break;
            case "media.set_label": FindAsset(p, a, refs).LabelId = Label(a); break;
            case "media.remove":
                var asset = FindAsset(p, a, refs);
                var occurrences = NestedMediaOperations.FindAssetOccurrences(p, asset.Id);
                NestedMediaOperations.RemoveAssetEverywhere(p, asset.Id);
                return new { asset_id = asset.Id, occurrences };
            case "folder.delete":
                return new { unfiled_assets = MediaPoolOperations.DeleteFolder(p, Required(a, "folder_id", refs)) };
            case "media.create_solid":
                var created = GeneratedSolidColor.Create(Required(a, "color", refs), s.Width, s.Height);
                p.Assets.Add(created);
                AliasMedia(a, refs, created.Id, created.Id, null);
                return new { asset_id = created.Id };
            case "media.set_solid":
                ProjectController.UpdateSolidColor(p, FindAsset(p, a, refs), Required(a, "color", refs));
                break;
            case "placeholder.fill_local":
                var sourcePath = Required(a, "resource_path", refs);
                var imported = ImportForFill(p, s, refs, prepared, webJobs,
                    new { resource_path = sourcePath }, "media.import_local", resourceProjectPath);
                var replaced = Clip(s, a, refs);
                PlaceholderService.Replace(p, replaced.Id, imported.Id, OptionalTime(a, "source_in_seconds", 0));
                AliasMedia(a, refs, replaced.Id, imported.Id, replaced.Id);
                return new { clip_id = replaced.Id, asset_id = imported.Id };
            case "placeholder.fill_url":
                var pending = Clip(s, a, refs);
                var url = Required(a, "url", refs);
                if (!WebMediaService.TryUrl(url, out var uri) ||
                    !WebMediaService.CompatibleWithKnownExtension(uri, s.Tracks.Single(track => track.Id == pending.TrackId).Kind))
                    throw new ArgumentException("Enlace incompatible con la pista.");
                var web = ImportForFill(p, s, refs, prepared, webJobs, new { url }, "media.import_url", resourceProjectPath);
                var sourceIn = OptionalTime(a, "source_in_seconds", 0);
                if (WebMediaService.IsPending(web))
                {
                    if (!PlaceholderService.IsPlaceholder(p.Assets.Single(item => item.Id == pending.AssetId)))
                        throw new ArgumentException("El medio ya no es una reserva.");
                    Unlocked(s, pending);
                    var kind = s.Tracks.Single(track => track.Id == pending.TrackId).Kind;
                    var stream = web.Streams.FirstOrDefault(item => item.Kind == kind);
                    if (stream == null)
                    {
                        stream = WebMediaService.CreateProvisionalStream(kind);
                        web.Streams.Add(stream);
                    }
                    stream.Duration = Rational.Time(Math.Max(stream.Duration.Seconds, sourceIn + pending.Duration.Seconds));
                    PlaceholderService.Replace(p, pending.Id, web.Id, sourceIn);
                    pending.Name = "Preparando medio…";
                    pending.WebAutoDurationSeconds = pending.Duration.Seconds;
                    pending.WebRequestedOutSeconds = sourceIn + pending.Duration.Seconds;
                }
                else PlaceholderService.Replace(p, pending.Id, web.Id, sourceIn);
                return new { clip_id = pending.Id, asset_id = web.Id };
            case "nested.set_child_properties":
                var root = Clip(s, a, refs);
                Unlocked(s, root);
                var childId = Required(a, "other_clip_id", refs);
                var child = NestedMediaOperations.FindChild(p, root.Id, childId)
                    ?? throw new ArgumentException("Componente interno no encontrado.");
                if (child.Track.Locked) throw new InvalidOperationException("La minipista está bloqueada.");
                NestedMediaOperations.SetChildProperties(p, root.Id, childId,
                    McpJson.String(a, "name") ?? child.Child.Name, McpJson.Bool(a, "enabled", child.Child.Enabled),
                    a.TryGetProperty("gain_db", out _) ? Bounded(a, "gain_db", -60, 12) : child.Child.GainDb,
                    a.TryGetProperty("balance", out _) ? Bounded(a, "balance", -1, 1) : child.Child.Balance);
                break;
            case "nested.set_transition":
                var transition = Optional(a, "catalog_id", refs);
                var mgt = transition == null ? null : MgtTransitionCatalog.Find(p, transition);
                NestedMediaOperations.SetVideoTransition(p, Required(a, "clip_id", refs), Required(a, "left_clip_id", refs),
                    Required(a, "right_clip_id", refs), transition,
                    a.TryGetProperty("repeat_edge_frames", out var repeat) ? repeat.GetBoolean() : null, mgt,
                    a.TryGetProperty("duration_frames", out var frames) ? frames.GetInt32() : null);
                break;
            case "mask.move":
            case "mask.set_shape":
            case "mask.set_shape_keyframe":
            case "mask.remove_shape_keyframe":
                EditShape(s, a, refs, op);
                break;
            case "subtitle.detach_audio":
                var subtitle = Clip(s, a, refs);
                Unlocked(s, subtitle);
                if (TranscriptOperations.AudioSourceId(s, subtitle) == null)
                    throw new ArgumentException("El clip no es un subtítulo vinculado.");
                subtitle.TranscriptId = null;
                subtitle.SubtitleAudioClipId = null;
                break;
            case "transcript.set_word_timing":
                var documentId = Required(a, "document_id", refs);
                var document = s.Transcriptions.Single(item => item.Id == documentId);
                var wordId = Required(a, "word_id", refs);
                var word = document.Words.Single(item => item.Id == wordId);
                word.Start = Time(a, "start_seconds");
                word.End = Time(a, "end_seconds");
                word.Text = McpJson.String(a, "text")?.Trim() ?? word.Text;
                document.Validate();
                break;
            case "mgt.import_transition":
                if (!MgtTransitionCatalog.ImportEnabled) throw new InvalidOperationException("La biblioteca MGT no admite importaciones en esta configuración.");
                var path = Required(a, "resource_path", refs);
                if (new FileInfo(path).Length > 256 * 1024) throw new InvalidDataException("La plantilla MGT supera 256 KiB.");
                var definition = MgtGpuTransition.Parse(File.ReadAllText(path));
                MgtGpuCanvasProgram.Check(definition);
                if (MgtTransitionCatalog.Supports(p, definition.Id) || AudioTransitionOperations.Supports(definition.Id))
                    throw new InvalidDataException("Ya existe una transición con ese identificador.");
                p.MgtTransitionLibrary.Add(definition);
                Alias(a, refs, definition.Id);
                return new { transition_id = definition.Id };
            default: throw new ArgumentException("Operación no implementada: " + op);
        }
        return null;
    }

    private static Asset ImportForFill(Project p, Sequence s, Dictionary<string, string> refs,
        PreparedChanges? prepared, List<string> jobs, object fields, string op, string? resourceProjectPath)
    {
        var values = JsonSerializer.SerializeToElement(fields).EnumerateObject().ToDictionary(item => item.Name, item => item.Value);
        foreach (var key in values.Keys.ToArray())
            values[key] = JsonSerializer.SerializeToElement(Resolve(values[key].GetString()!, refs));
        values["result"] = JsonSerializer.SerializeToElement("fill");
        var aliases = new Dictionary<string, string>();
        ExecuteAdditionalInSequence(p, s, JsonSerializer.SerializeToElement(values), op, aliases, prepared?.Assets, jobs, resourceProjectPath);
        return p.Assets.Single(asset => asset.Id == aliases["$fill.asset_id"]);
    }

    private static Clip[] Selection(Sequence sequence, JsonElement action, Dictionary<string, string> refs, bool editable = true)
    {
        var ids = Ids(action, "clip_ids", refs).ToHashSet();
        var clips = sequence.Clips.Where(clip => ids.Contains(clip.Id)).ToArray();
        if (clips.Length != ids.Count || clips.Length == 0) throw new ArgumentException("Selecciona medios existentes.");
        if (editable) foreach (var clip in clips) Unlocked(sequence, clip);
        return clips;
    }

    private static Asset FindAsset(Project p, JsonElement a, Dictionary<string, string> refs)
    {
        var id = Required(a, "asset_id", refs);
        return p.Assets.SingleOrDefault(asset => asset.Id == id) ?? throw new ArgumentException("Medio no encontrado.");
    }

    private static string? Label(JsonElement a)
    {
        var label = a.GetProperty("label_id").GetString();
        return MediaLabelPalette.IsValid(label) ? label : throw new ArgumentException("Etiqueta desconocida.");
    }

    private static double Bounded(JsonElement a, string key, double min, double max)
    {
        var value = McpJson.Number(a, key);
        return double.IsFinite(value) && value >= min && value <= max ? value : throw new ArgumentOutOfRangeException(key);
    }

    private static void SetRouting(Project p, Sequence s, JsonElement a, Dictionary<string, string> refs)
    {
        var clip = Clip(s, a, refs);
        Unlocked(s, clip);
        var channels = p.Assets.Single(asset => asset.Id == clip.AssetId).Streams
            .SingleOrDefault(stream => stream.Id == clip.StreamId && stream.Kind == "audio")?.Channels;
        if (channels is not > 0 || clip.NestedContent != null) throw new ArgumentException("El clip no tiene canales de origen editables.");
        if (McpJson.Bool(a, "reset")) { clip.AudioChannelRouting = null; return; }
        var current = clip.AudioChannelRouting ?? AudioChannelRouting.Original(channels.Value);
        clip.AudioChannelRouting = new(Channel("left", current.Left), Channel("right", current.Right))
        {
            MuteLeft = McpJson.Bool(a, "mute_left", current.MuteLeft),
            MuteRight = McpJson.Bool(a, "mute_right", current.MuteRight)
        };
        int? Channel(string field, int? prior)
        {
            if (!a.TryGetProperty(field, out var selected)) return prior;
            if (selected.ValueKind == JsonValueKind.Null) return null;
            return selected.TryGetInt32(out var channel) && channel >= 0 && channel < channels ? channel :
                throw new ArgumentOutOfRangeException(field);
        }
    }

    private static void EditShape(Sequence sequence, JsonElement a, Dictionary<string, string> refs, string op)
    {
        var clip = Clip(sequence, a, refs);
        Unlocked(sequence, clip);
        var layers = ClipMaskStack.Edit(clip);
        var id = Required(a, "mask_id", refs);
        var layer = layers.Single(item => item.Id == id);
        if (op == "mask.move")
        {
            var index = a.GetProperty("index").GetInt32();
            if (index < 0 || index >= layers.Count) throw new ArgumentOutOfRangeException("index");
            layers.Remove(layer);
            layers.Insert(index, layer);
            return;
        }
        if (layer.Kind != "shape") throw new ArgumentException("Selecciona una máscara vectorial.");
        var fps = Math.Max(1, sequence.Fps.Seconds);
        if (op == "mask.remove_shape_keyframe")
        {
            var at = Time(a, "source_seconds");
            layer.ShapeKeyframes.RemoveAll(key => Math.Abs(key.SourceSeconds - at) <= .5 / fps + .000001);
            return;
        }
        var geometry = a.GetProperty("shape").Deserialize<ShapeMask>() ?? throw new ArgumentException("Falta shape.");
        geometry.Validate();
        if (op == "mask.set_shape") layer.Shape = geometry;
        else ShapeMaskAnimation.Upsert(layer, Time(a, "source_seconds"), fps, geometry);
    }
}

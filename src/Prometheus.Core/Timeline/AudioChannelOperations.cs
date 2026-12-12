using System.Text.Json;
using Prometheus.Core.Model;

namespace Prometheus.Core.Timeline;

public static class AudioChannelOperations
{
    public static Clip SeparateOutputs(Project project, string clipId)
    {
        var (sequence, original, track, channels) = Find(project, clipId);
        var routing = original.AudioChannelRouting ?? AudioChannelRouting.Original(channels);
        if (routing.Left is not { } left || left < 0 || left >= channels ||
            routing.Right is not { } right || right < 0 || right >= channels || left == right)
            throw new InvalidOperationException("Selecciona dos canales de origen distintos antes de separarlos.");

        var companion = CopyToTrack(sequence, original, track, " (R)");
        original.AudioChannelRouting = new(left, null) { MuteLeft = routing.MuteLeft };
        companion.AudioChannelRouting = new(null, right) { MuteRight = routing.MuteRight };
        original.Name += " (L)";
        return companion;
    }

    public static Clip AddSourceChannel(Project project, string clipId, int channel)
    {
        var (sequence, original, track, channels) = Find(project, clipId);
        if (channel < 0 || channel >= channels) throw new ArgumentOutOfRangeException(nameof(channel));
        var routing = original.AudioChannelRouting ?? AudioChannelRouting.Original(channels);
        if (routing.Left == channel || routing.Right == channel)
            throw new InvalidOperationException("Ese canal ya está asignado a una salida. Puedes separar las salidas para editarlo en su propia pista.");

        var companion = CopyToTrack(sequence, original, track, $" (canal {channel + 1})");
        companion.AudioChannelRouting = new(channel, channel);
        companion.Balance = 0;
        return companion;
    }

    private static (Sequence Sequence, Clip Clip, Track Track, int Channels) Find(Project project, string id)
    {
        var sequence = project.ActiveSequence ?? throw new InvalidOperationException("No hay un montaje activo.");
        var clip = sequence.Clips.FirstOrDefault(item => item.Id == id);
        var track = sequence.Tracks.FirstOrDefault(item => item.Id == clip?.TrackId);
        var stream = project.Assets.FirstOrDefault(item => item.Id == clip?.AssetId)?
            .Streams.FirstOrDefault(item => item.Id == clip?.StreamId && item.Kind == "audio");
        if (clip == null || track?.Kind != "audio" || track.Locked || clip.NestedContent != null || stream?.Channels is not > 0)
            throw new InvalidOperationException("Selecciona una cápsula de audio en una pista desbloqueada.");
        if (sequence.AudioTransitions.Any(item => item.RightClipId != null && (item.ClipId == id || item.RightClipId == id)))
            throw new InvalidOperationException("Retira el fundido cruzado de esta cápsula antes de separar sus canales.");
        return (sequence, clip, track, stream.Channels.Value);
    }

    private static Clip CopyToTrack(Sequence sequence, Clip original, Track sourceTrack, string suffix)
    {
        var newTrack = CollisionEngine.AddTrack(sequence, "audio");
        newTrack.Enabled = sourceTrack.Enabled;
        newTrack.Solo = sourceTrack.Solo;
        newTrack.GainDb = sourceTrack.GainDb;
        newTrack.Balance = sourceTrack.Balance;
        newTrack.Effects = JsonSerializer.Deserialize<List<EffectInstance>>(JsonSerializer.Serialize(sourceTrack.Effects))!;
        foreach (var effect in newTrack.Effects) effect.Id = Guid.NewGuid().ToString("N");

        var companion = CollisionEngine.CopyClip(original);
        companion.Name += suffix;
        companion.TrackId = newTrack.Id;
        companion.TranscriptId = null;
        sequence.Clips.Add(companion);
        var fades = sequence.AudioTransitions.Where(item => item.ClipId == original.Id).ToArray();
        foreach (var fade in fades)
            sequence.AudioTransitions.Add(new AudioTransition { ClipId = companion.Id, Kind = fade.Kind, DurationSeconds = fade.DurationSeconds });
        var group = sequence.LinkGroups.FirstOrDefault(item => item.ClipIds.Contains(original.Id));
        if (group == null) sequence.LinkGroups.Add(new LinkGroup { ClipIds = [original.Id, companion.Id] });
        else group.ClipIds.Add(companion.Id);
        return companion;
    }
}

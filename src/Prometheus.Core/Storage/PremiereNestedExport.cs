using Prometheus.Core.Model;
using Prometheus.Core.Primitives;

namespace Prometheus.Core.Storage;

/// <summary>Builds independent child sequences while sharing a child between matching linked picture and sound.</summary>
internal sealed class PremiereNestedExport(Sequence parent, HashSet<string> names, IReadOnlyDictionary<string, LinkGroup> groups)
{
    private readonly Dictionary<string, Clip> _clips = parent.Clips.ToDictionary(clip => clip.Id);
    private readonly Dictionary<(string Link, string Asset, Rational Start, Rational In, Rational Duration, Rational Speed), Sequence> _children = [];

    public Sequence ChildFor(Clip clip)
    {
        var group = groups.GetValueOrDefault(clip.Id);
        var placement = (group?.Id ?? clip.Id, clip.AssetId, clip.TimelineStart, clip.SourceIn, clip.Duration, clip.Speed);
        if (_children.TryGetValue(placement, out var child)) return child;

        var picture = group?.ClipIds.Select(id => _clips.GetValueOrDefault(id))
            .FirstOrDefault(peer => peer is { NestedRole: "video", NestedContent: not null } &&
                peer.AssetId == clip.AssetId && peer.TimelineStart == clip.TimelineStart &&
                peer.SourceIn == clip.SourceIn && peer.Duration == clip.Duration && peer.Speed == clip.Speed);
        var representative = picture ?? clip;
        var name = representative.Name.Trim();
        if (name.Length == 0) name = "Medio anidado";
        var uniqueName = name;
        for (var suffix = 2; !names.Add(uniqueName); suffix++) uniqueName = $"{name} {suffix}";
        var content = representative.NestedContent!;
        child = new Sequence
        {
            Name = uniqueName, Width = parent.Width, Height = parent.Height, Fps = parent.Fps,
            MixSampleRate = parent.MixSampleRate, MixChannels = parent.MixChannels,
            Tracks = content.Tracks, Clips = content.Clips, LinkGroups = content.LinkGroups, Markers = content.Markers,
            VideoTransitions = content.VideoTransitions, AudioTransitions = content.AudioTransitions
        };
        _children.Add(placement, child);
        return child;
    }
}

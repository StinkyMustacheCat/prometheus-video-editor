using Prometheus.Core.Model;

namespace Prometheus.Core.Timeline;

public static class ClipLinkOperations
{
    public static void Link(Sequence sequence, IEnumerable<string> clipIds)
    {
        var ids = clipIds.ToHashSet(StringComparer.Ordinal);
        var clips = sequence.Clips.Where(clip => ids.Contains(clip.Id)).ToArray();
        if (ids.Count < 2 || clips.Length != ids.Count)
            throw new ArgumentException("Se requieren dos o más medios existentes");
        if (sequence.Tracks.Any(track => track.Locked && clips.Any(clip => clip.TrackId == track.Id)))
            throw new InvalidOperationException("Hay medios en una pista bloqueada");

        var existing = sequence.LinkGroups.Where(group => group.ClipIds.Any(ids.Contains)).ToArray();
        if (existing.Length == 1 && ids.SetEquals(existing[0].ClipIds)) return;
        if (existing.Length > 0)
            throw new InvalidOperationException("Desvincula los medios antes de crear otro vínculo");

        sequence.LinkGroups.Add(new LinkGroup { ClipIds = ids.ToList() });
    }

    // Read-only normalization for interchange and edits on older projects.
    public static List<LinkGroup> Normalize(Sequence sequence, out bool changed)
    {
        var valid = sequence.Clips.Select(clip => clip.Id).ToHashSet(StringComparer.Ordinal);
        var links = sequence.LinkGroups;
        var parents = Enumerable.Range(0, links.Count).ToArray();
        var owners = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < links.Count; i++)
        {
            foreach (var id in links[i].ClipIds.Where(valid.Contains))
            {
                if (owners.TryAdd(id, i)) continue;
                var left = Root(owners[id]);
                var right = Root(i);
                parents[Math.Max(left, right)] = Math.Min(left, right);
            }
        }

        var normalized = owners.GroupBy(entry => Root(entry.Value))
            .Where(component => component.Count() >= 2)
            .Select(component => new LinkGroup
            {
                Id = links[component.Key].Id,
                ClipIds = component.Select(entry => entry.Key).ToList()
            }).ToList();
        changed = normalized.Count != links.Count ||
            !normalized.Zip(links).All(pair => pair.First.ClipIds.SequenceEqual(pair.Second.ClipIds));
        return normalized;

        int Root(int index)
        {
            while (parents[index] != index)
            {
                parents[index] = parents[parents[index]];
                index = parents[index];
            }
            return index;
        }
    }

    public static Dictionary<string, LinkGroup> Index(IEnumerable<LinkGroup> links) =>
        links.SelectMany(group => group.ClipIds.Select(id => (id, group)))
            .ToDictionary(entry => entry.id, entry => entry.group, StringComparer.Ordinal);

    public static string ExportWarning(Sequence sequence) =>
        $"Se normalizaron los vínculos A/V de «{sequence.Name}» en la exportación.";
}


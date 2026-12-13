using System.Xml.Linq;
using Prometheus.Core.Model;
using Prometheus.Core.Timeline;

namespace Prometheus.Core.Storage;

public sealed record PremiereSequenceChoice(string Name, IReadOnlyList<string> UsedBy);

internal sealed class PremiereNestedImport(
    Action<PremiereNestedImport, XElement, Project, Sequence, HashSet<string>> read,
    Func<XElement, string> name)
{
    private const int MaxExpandedPlacements = 4096;
    private readonly HashSet<XElement> _ancestors = [];
    private int _placementCount;

    public static IReadOnlyList<PremiereSequenceChoice> Describe(IReadOnlyList<XElement> sequences,
        Func<XElement, string> name, Func<XElement, IEnumerable<XElement>> children)
    {
        var parents = sequences.SelectMany(parent => children(parent).Distinct()
            .Select(child => (Child: child, Parent: name(parent)))).ToLookup(item => item.Child, item => item.Parent);
        return sequences.Select(sequence => new PremiereSequenceChoice(name(sequence),
            parents[sequence].Distinct(StringComparer.Ordinal).ToArray())).ToArray();
    }

    public void Read(XElement source, Project project, Sequence target, HashSet<string> warnings)
    {
        if (_ancestors.Count >= NestedMediaOperations.MaxDepth)
            throw new InvalidDataException($"«{name(source)}» supera el número de niveles anidados admitidos.");
        if (!_ancestors.Add(source))
            throw new InvalidDataException($"«{name(source)}» contiene una referencia circular.");
        try { read(this, source, project, target, warnings); }
        finally { _ancestors.Remove(source); }
    }

    public void Attach(Project project, Sequence parent, Dictionary<Clip, XElement> references, HashSet<string> warnings)
    {
        if (references.Count == 0) return;
        var groups = parent.LinkGroups.SelectMany(group => group.ClipIds.Select(id => (Id: id, Group: group.Id)))
            .ToDictionary(item => item.Id, item => item.Group);
        var tracks = parent.Tracks.ToDictionary(track => track.Id);
        var placements = parent.Clips.Where(references.ContainsKey).GroupBy(clip =>
            (Child: references[clip], Link: groups.GetValueOrDefault(clip.Id) ?? clip.Id, clip.TimelineStart, clip.SourceIn, clip.Duration, clip.Speed));
        var omitted = new HashSet<string>();
        foreach (var placement in placements)
        {
            var child = new Sequence { Name = name(placement.Key.Child) };
            if (++_placementCount > MaxExpandedPlacements)
                throw new InvalidDataException("Las secuencias seleccionadas generan demasiadas cápsulas anidadas.");
            var childWarnings = new HashSet<string>(StringComparer.Ordinal);
            Read(placement.Key.Child, project, child, childWarnings);
            foreach (var warning in childWarnings) warnings.Add($"«{child.Name}» · {warning}");

            var childLanes = child.Tracks.ToDictionary(track => track.Id, track => track.Kind);
            var childKinds = child.Clips.Select(clip => childLanes[clip.TrackId]).ToHashSet();
            var components = new Dictionary<string, Clip>(StringComparer.Ordinal);
            foreach (var clip in placement.OrderByDescending(clip => clip.Enabled && tracks[clip.TrackId].Enabled))
            {
                var kind = tracks[clip.TrackId].Kind;
                if (!childKinds.Contains(kind))
                {
                    if (kind == "video") warnings.Add($"«{child.Name}» no contiene clips de vídeo para esa aparición.");
                    omitted.Add(clip.Id);
                }
                else if (!components.TryAdd(kind, clip))
                {
                    warnings.Add($"«{child.Name}» tiene componentes {(kind == "audio" ? "de audio" : "visuales")} adicionales. Se usó uno por tipo.");
                    omitted.Add(clip.Id);
                }
            }

            if (components.Count == 0) continue;
            if (child.Markers.Count > 0)
                warnings.Add($"Para conservar los marcadores de «{child.Name}», ábrela también como montaje.");
            if (components.ContainsKey("video") && (child.Width, child.Height) != (parent.Width, parent.Height))
                warnings.Add($"«{child.Name}» usa otro tamaño de lienzo. Revisa su encuadre dentro de la cápsula.");
            NestedMediaOperations.AttachSequence(project, parent, child, components);
        }
        if (omitted.Count == 0) return;
        parent.Clips.RemoveAll(clip => omitted.Contains(clip.Id));
        foreach (var group in parent.LinkGroups) group.ClipIds.RemoveAll(omitted.Contains);
        parent.LinkGroups.RemoveAll(group => group.ClipIds.Count < 2);
    }
}

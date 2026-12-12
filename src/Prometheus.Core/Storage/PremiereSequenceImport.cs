using Prometheus.Core.Model;
using Prometheus.Core.Timeline;

namespace Prometheus.Core.Storage;

internal static class PremiereSequenceImport
{
    public static PremiereXmlImport Convert(string projectName, IReadOnlyList<string> names, IReadOnlyList<int> indexes,
        Action<int, Project, Sequence, HashSet<string>> read)
    {
        var selected = indexes.Distinct().Order().ToArray();
        if (selected.Length == 0 || selected[0] < 0 || selected[^1] >= names.Count)
            throw new ArgumentOutOfRangeException(nameof(indexes), "Selecciona secuencias válidas de Premiere.");

        var project = ProjectStore.CreateNew(projectName);
        project.Sequences.Clear();
        var warnings = new List<string>();
        foreach (var index in selected)
        {
            var sequence = SequenceOperations.Create(project, names[index]);
            sequence.Tracks.Clear();
            var sequenceWarnings = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                read(index, project, sequence, sequenceWarnings);
            }
            catch (InvalidDataException error) when (selected.Length > 1)
            {
                throw new InvalidDataException($"«{sequence.Name}» no se pudo importar. {error.Message}", error);
            }
            warnings.AddRange(selected.Length == 1 ? sequenceWarnings : sequenceWarnings.Select(warning => $"«{sequence.Name}» · {warning}"));
        }
        project.ActiveSequenceId = project.Sequences[0].Id;
        return new(project, warnings);
    }
}

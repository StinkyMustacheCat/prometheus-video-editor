using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Prometheus.Core.Storage;

namespace Prometheus.Client.Services;

internal sealed class PremiereImportService(
    IReadOnlyList<PremiereSequenceChoice> choices, Func<IReadOnlyList<int>, PremiereXmlImport> convert)
{
    public IReadOnlyList<PremiereSequenceChoice> Choices => choices;

    public int[] RecommendedIndexes => choices.Select((sequence, index) => (sequence, index))
        .Where(item => item.sequence.UsedBy.Count == 0).Select(item => item.index).DefaultIfEmpty(0).ToArray();

    public static PremiereImportService Read(string path)
    {
        switch (Path.GetExtension(path).ToLowerInvariant())
        {
            case ".prproj":
                var native = PremiereProjectDocument.Read(path);
                return new(native.ImportChoices, native.ConvertSequences);
            case ".xml":
                var interchange = PremiereXmlDocument.Read(path);
                return new(interchange.ImportChoices, interchange.ConvertSequences);
            default:
                throw new ArgumentException("El archivo debe terminar en .xml o .prproj.");
        }
    }

    public PremiereXmlImport Convert(IReadOnlyList<int> indexes) => convert(indexes);

    public async Task<PremiereXmlImport> PrepareAsync(IReadOnlyList<int> indexes, CancellationToken cancellation = default)
    {
        var result = await Task.Run(() => Convert(indexes), cancellation);
        var warnings = result.Warnings.ToList();
        foreach (var asset in result.Project.Assets)
        {
            cancellation.ThrowIfCancellationRequested();
            var mediaPath = asset.EffectiveLocator?.Path;
            if (mediaPath == null || !File.Exists(mediaPath)) continue;
            try
            {
                var probe = await LocalMediaService.ProbeAsync(mediaPath, cancellation);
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
        return result with { Warnings = warnings };
    }
}

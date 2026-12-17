using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Prometheus.Core.Model;
using Prometheus.Core.Storage;

namespace Prometheus.Client.Services;

public enum PremiereTransitionDelivery
{
    KeepAndRender,
    Keep,
    Cuts,
    Render
}

public sealed record PremiereDeliveryOptions(
    PremiereTransitionDelivery Transitions, bool RenderMgt, bool RenderNested, bool Subtitles, bool CollectMedia);

public sealed record PremiereDeliveryResult(IReadOnlyList<string> Projects, IReadOnlyList<string> Subtitles,
    string? MediaFolder, IReadOnlyList<string> Warnings);

public static class PremiereDeliveryService
{
    public static Task<PremiereDeliveryResult> WriteAsync(Project source, string? sourcePath, string destination,
        IReadOnlyList<int> indexes, PremiereDeliveryOptions options, IProgress<string>? progress, CancellationToken cancellation,
        bool overwrite = true) =>
        WriteAsync(source, sourcePath, destination, indexes, options, progress, cancellation,
            (project, path, settings, media) => PremiereRenderService.PrepareAsync(project, sourcePath, path,
                settings, progress, cancellation, media), overwrite);

    internal static async Task<PremiereDeliveryResult> WriteAsync(Project source, string? sourcePath, string destination,
        IReadOnlyList<int> indexes, PremiereDeliveryOptions options, IProgress<string>? progress, CancellationToken cancellation,
        Func<Project, string, PremiereRenderOptions, string, Task<IReadOnlyList<string>>> render, bool overwrite = true)
    {
        destination = Path.GetFullPath(destination);
        var extension = Path.GetExtension(destination);
        var native = extension.Equals(".prproj", StringComparison.OrdinalIgnoreCase);
        if (!native && !extension.Equals(".xml", StringComparison.OrdinalIgnoreCase))
            throw new IOException("El archivo de entrega debe terminar en .xml o .prproj.");
        if (!overwrite && File.Exists(destination))
            throw new IOException("El archivo de salida ya existe.");
        var selected = indexes.Distinct().Order().ToArray();
        if (selected.Length == 0 || selected.Any(index => index < 0 || index >= source.Sequences.Count))
            throw new ArgumentException("Selecciona al menos un montaje disponible.", nameof(indexes));

        var project = ProjectStore.Clone(source);
        var active = project.ActiveSequenceId;
        var activeIndex = project.Sequences.FindIndex(sequence => sequence.Id == active);
        var primaryIndex = selected.Contains(activeIndex) ? activeIndex : selected[0];
        var keep = options.Transitions is PremiereTransitionDelivery.KeepAndRender or PremiereTransitionDelivery.Keep;
        var renderSettings = new PremiereRenderOptions(options.RenderMgt,
            options.Transitions is PremiereTransitionDelivery.KeepAndRender or PremiereTransitionDelivery.Render,
            options.RenderNested, keep);
        var warnings = new HashSet<string>(StringComparer.Ordinal);
        var documents = new List<string>();
        var subtitles = new List<string>();
        var pending = new List<(string Stage, string Final)>();
        var published = new List<string>();
        var stem = Path.Combine(Path.GetDirectoryName(destination)!, Path.GetFileNameWithoutExtension(destination));
        var mediaFolder = Available(stem + " - medios", "");
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { destination };
        var mediaIndex = 0;
        var ownsMediaFolder = false;
        try
        {
            if (options.CollectMedia)
                await CopySourcesAsync();
            foreach (var index in selected)
            {
                var sequence = project.Sequences[index];
                project.ActiveSequenceId = sequence.Id;
                var path = native || index == primaryIndex ? destination :
                    Reserve(stem + " - " + FileLabel(sequence.Name), extension);
                if (renderSettings.Mgt || renderSettings.Transitions || renderSettings.Nested)
                {
                    EnsureMediaFolder();
                    await PrepareAsync(sequence, path, 0);
                }
                if (native) continue;
                cancellation.ThrowIfCancellationRequested();
                progress?.Report($"Escribiendo XML · {sequence.Name}");
                var output = PremiereXmlExport.Create(project, sourcePath, options.Subtitles, keep);
                output.Document.Save(Stage(path));
                documents.Add(path);
                warnings.UnionWith(output.Warnings);
                if (output.Subtitles != null)
                {
                    var sidecar = Reserve(Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path)), ".srt");
                    await File.WriteAllTextAsync(Stage(sidecar), output.Subtitles, cancellation);
                    subtitles.Add(sidecar);
                }
            }

            if (native)
            {
                project.ActiveSequenceId = active;
                progress?.Report("Escribiendo proyecto de Premiere…");
                warnings.UnionWith(PremiereProjectExport.Write(project, sourcePath, Stage(destination), selected, keep));
                documents.Add(destination);
            }

            cancellation.ThrowIfCancellationRequested();
            // The user-selected file is replaced only once the sidecars and companion projects are ready.
            foreach (var (stage, path) in pending.OrderBy(item => item.Final.Equals(destination, StringComparison.OrdinalIgnoreCase)))
            {
                var primary = path.Equals(destination, StringComparison.OrdinalIgnoreCase);
                File.Move(stage, path, overwrite: primary && overwrite);
                if (!primary) published.Add(path);
            }
        }
        catch
        {
            foreach (var path in published) File.Delete(path);
            if (ownsMediaFolder) Directory.Delete(mediaFolder, recursive: true);
            throw;
        }
        finally
        {
            foreach (var (stage, _) in pending)
                if (File.Exists(stage)) File.Delete(stage);
        }

        if (ownsMediaFolder && !Directory.EnumerateFileSystemEntries(mediaFolder).Any())
        {
            Directory.Delete(mediaFolder);
            ownsMediaFolder = false;
        }
        return new(documents, subtitles, ownsMediaFolder ? mediaFolder : null, warnings.ToArray());

        async Task PrepareAsync(Sequence sequence, string path, int depth)
        {
            cancellation.ThrowIfCancellationRequested();
            if (depth >= 16) throw new InvalidDataException("Demasiados niveles de medios anidados para Premiere.");
            project.ActiveSequenceId = sequence.Id;
            var media = Path.Combine(mediaFolder, $"Render {++mediaIndex:000} - {FileLabel(sequence.Name)}");
            warnings.UnionWith(await render(project, path, renderSettings, media));

            // Editable linked picture and sound must refer to the same prepared child sequence.
            foreach (var placement in PremiereRenderService.NestedPlacements(sequence, sequence.Tracks.ToDictionary(track => track.Id)))
            {
                var owner = placement.FirstOrDefault(clip => clip.NestedRole == "video") ?? placement[0];
                var content = owner.NestedContent!;
                var child = new Sequence
                {
                    Name = owner.Name, Width = sequence.Width, Height = sequence.Height, Fps = sequence.Fps,
                    ColorSpace = sequence.ColorSpace, MixChannels = sequence.MixChannels, MixSampleRate = sequence.MixSampleRate,
                    Tracks = content.Tracks, Clips = content.Clips, LinkGroups = content.LinkGroups,
                    EditGroups = content.EditGroups, Markers = content.Markers,
                    VideoTransitions = content.VideoTransitions, AudioTransitions = content.AudioTransitions
                };
                project.Sequences.Add(child);
                try
                {
                    await PrepareAsync(child, path, depth + 1);
                    foreach (var clip in placement) clip.NestedContent = content;
                }
                finally
                {
                    project.Sequences.Remove(child);
                    project.ActiveSequenceId = sequence.Id;
                }
            }
        }

        async Task CopySourcesAsync()
        {
            var ids = selected.SelectMany(index => Clips(project.Sequences[index].Clips)).Select(clip => clip.AssetId).ToHashSet();
            var copies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var asset in project.Assets.Where(asset => ids.Contains(asset.Id) && asset.Source.Kind is not ("mgt" or "generated")))
            {
                cancellation.ThrowIfCancellationRequested();
                if (PremiereXmlExport.ResolvePath(asset, sourcePath) is not { } original || !File.Exists(original)) continue;
                if (!copies.TryGetValue(original, out var output))
                {
                    EnsureMediaFolder();
                    var local = Path.Combine(mediaFolder, "Originales");
                    Directory.CreateDirectory(local);
                    output = Path.Combine(local, $"{copies.Count + 1:000} " + Path.GetFileName(original));
                    progress?.Report($"Copiando medio · {asset.Name}");
                    await using var input = File.OpenRead(original);
                    await using var target = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    await input.CopyToAsync(target, cancellation);
                    copies.Add(original, output);
                }
                asset.Source.Uri = output;
                asset.Representations = [new MediaRepresentation { Locator = new Locator(output) }];
            }
        }

        void EnsureMediaFolder()
        {
            if (ownsMediaFolder) return;
            var reservation = Path.Combine(Path.GetDirectoryName(mediaFolder)!, ".prometheus-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(reservation);
            try
            {
                while (true)
                {
                    try
                    {
                        Directory.Move(reservation, mediaFolder);
                        ownsMediaFolder = true;
                        return;
                    }
                    catch (IOException) when (Directory.Exists(mediaFolder) || File.Exists(mediaFolder))
                    {
                        mediaFolder = Available(stem + " - medios", "");
                    }
                }
            }
            finally
            {
                if (Directory.Exists(reservation)) Directory.Delete(reservation);
            }
        }

        string Stage(string path)
        {
            var stage = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            pending.Add((stage, path));
            return stage;
        }

        string Reserve(string stem, string suffix)
        {
            var path = Available(stem, suffix, used);
            used.Add(path);
            return path;
        }
    }

    internal static IEnumerable<Clip> Clips(IEnumerable<Clip> clips)
    {
        foreach (var clip in clips)
        {
            yield return clip;
            if (clip.NestedContent != null)
                foreach (var child in Clips(clip.NestedContent.Clips)) yield return child;
        }
    }

    private static string Available(string stem, string suffix, HashSet<string>? used = null)
    {
        var candidate = stem + suffix;
        for (var i = 2; File.Exists(candidate) || Directory.Exists(candidate) || used?.Contains(candidate) == true; i++)
            candidate = $"{stem} ({i}){suffix}";
        return candidate;
    }

    private static string FileLabel(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var label = new string(value.Take(55).Select(character => invalid.Contains(character) ? '_' : character).ToArray()).Trim(' ', '.');
        return label.Length == 0 ? "Montaje" : label;
    }
}

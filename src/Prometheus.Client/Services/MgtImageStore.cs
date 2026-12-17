using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using Prometheus.Core.Model;
using Prometheus.Core.Storage;
using SkiaSharp;

namespace Prometheus.Client.Services;

internal static class MgtImageStore
{
    internal const string Kind = "mgt-image";
    private const int MaxBytes = 10_000_000;
    private const int MaxClipBytes = 25_000_000;
    private static readonly string Staging = Path.Combine(Path.GetTempPath(), "Prometheus", "MgtImages");

    internal sealed record PreparedImage(string Source, string Id, string Extension);

    internal static bool TryGetImage(JsonElement value, out string id, out string name)
    {
        id = name = "";
        if (value.ValueKind != JsonValueKind.Object ||
            !value.TryGetProperty("image_resource", out var resource) || resource.ValueKind != JsonValueKind.String ||
            !value.TryGetProperty("name", out var label) || label.ValueKind != JsonValueKind.String)
            return false;
        id = resource.GetString()!;
        name = label.GetString()!;
        return id.Length > 0;
    }

    internal static EffectResource Import(string path, string? projectPath)
    {
        var bytes = ReadImageFile(path);
        return Store(Inspect(path, bytes), bytes, projectPath);
    }

    internal static PreparedImage Prepare(string path) => Inspect(path, ReadImageFile(path));

    internal static EffectResource Import(PreparedImage image, string? projectPath)
    {
        var bytes = ReadImageFile(image.Source);
        if (ImageId(bytes) != image.Id)
            throw new InvalidDataException("La imagen MGT cambió desde la evaluación. Vuelve a evaluar el lote.");
        return Store(image, bytes, projectPath);
    }

    private static PreparedImage Inspect(string path, byte[] bytes)
    {
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data) ?? throw new InvalidDataException("No se pudo leer la imagen.");
        var extension = codec.EncodedFormat switch
        {
            SKEncodedImageFormat.Png => ".png",
            SKEncodedImageFormat.Jpeg => ".jpg",
            SKEncodedImageFormat.Webp => ".webp",
            _ => throw new InvalidDataException("Selecciona una imagen PNG, JPEG o WebP.")
        };
        if (codec.FrameCount > 1)
            throw new InvalidDataException("Selecciona una imagen estática. El movimiento lo aplica la plantilla MGT.");
        if (codec.Info.Width is < 1 or > 4096 || codec.Info.Height is < 1 or > 4096)
            throw new InvalidDataException("La imagen supera 4096 píxeles por lado.");
        using var bitmap = new SKBitmap(new SKImageInfo(codec.Info.Width, codec.Info.Height));
        if (codec.GetPixels(bitmap.Info, bitmap.GetPixels()) != SKCodecResult.Success)
            throw new InvalidDataException("El archivo de imagen está incompleto o dañado.");

        return new(path, ImageId(bytes), extension);
    }

    private static EffectResource Store(PreparedImage image, byte[] bytes, string? projectPath)
    {
        var folder = projectPath == null ? Staging : Path.Combine(ProjectStorage.GetDataDirectory(projectPath), "recursos", "mgt");
        Directory.CreateDirectory(folder);
        var destination = Path.Combine(folder, image.Id + image.Extension);
        if (!File.Exists(destination) || !HasExpectedContent(destination, image.Id))
        {
            var temporary = destination + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllBytes(temporary, bytes);
                File.Move(temporary, destination, overwrite: true);
            }
            finally { File.Delete(temporary); }
        }
        return new EffectResource { Id = image.Id, Kind = Kind, Uri = destination };
    }

    internal static void Assign(Project project, Clip clip, string parameterId, EffectResource resource,
        string fileName, string? resourceProjectPath)
    {
        SetResource(project, resource);
        clip.MgtOverrides[parameterId] = JsonSerializer.SerializeToElement(new
        {
            image_resource = resource.Id, name = fileName
        });
        CheckBudget(Bindings(project, clip.MgtOverrides, resourceProjectPath));
    }

    internal static void SetResource(Project project, EffectResource resource)
    {
        var stored = project.EffectResources.FindIndex(r => r.Kind == Kind && r.Id == resource.Id);
        if (stored < 0) project.EffectResources.Add(resource);
        else project.EffectResources[stored] = resource;
    }

    internal static Dictionary<string, string>? Bindings(Project project,
        IReadOnlyDictionary<string, JsonElement> overrides, string? projectPath)
    {
        Dictionary<string, string>? result = null;
        foreach (var value in overrides.Values)
        {
            if (!TryGetImage(value, out var id, out var name) || result?.ContainsKey(id) == true) continue;
            var resource = project.EffectResources.Find(r => r.Kind == Kind && r.Id == id)
                ?? throw new FileNotFoundException("Falta la imagen MGT «" + name + "» en el proyecto.");
            (result ??= new(StringComparer.Ordinal)).Add(id, Resolve(resource, projectPath));
        }
        return result;
    }

    internal static void CheckBudget(IReadOnlyDictionary<string, string>? bindings)
    {
        if (bindings?.Values.Select(path => new FileInfo(path)).Where(file => file.Exists)
                .Sum(file => file.Length) > MaxClipBytes)
            throw new InvalidDataException("Las imágenes cargadas en un mismo clip MGT admiten hasta 25 MB en total.");
    }

    internal static string DataUrl(string id, string path)
    {
        var mime = Path.GetExtension(path) switch
        {
            ".png" => "image/png",
            ".jpg" => "image/jpeg",
            ".webp" => "image/webp",
            _ => throw new InvalidDataException("Formato de imagen MGT incompatible.")
        };
        var bytes = ReadImageFile(path);
        if (id != ImageId(bytes))
            throw new InvalidDataException("La copia de imagen MGT fue modificada fuera de Prometheus.");
        return "data:" + mime + ";base64," + Convert.ToBase64String(bytes);
    }

    internal static void Open(Project project, string projectPath, bool recovered = false)
    {
        foreach (var image in project.EffectResources.Where(r => r.Kind == Kind && r.Relative))
        {
            var source = Resolve(image, projectPath);
            if (recovered && File.Exists(source))
            {
                var staged = Path.Combine(Staging, Path.GetFileName(source));
                ProjectStorage.CopyResourceTransactional(source, staged);
                source = staged;
            }
            image.Uri = source;
            image.Relative = false;
        }
    }

    internal static void CopyReferenced(Project project, string? sourcePath, string targetPath)
    {
        var used = ReferencedIds(project);
        project.EffectResources.RemoveAll(r => r.Kind == Kind && !used.Contains(r.Id));
        foreach (var image in project.EffectResources.Where(r => r.Kind == Kind))
        {
            var source = Resolve(image, sourcePath);
            if (!File.Exists(source))
            {
                image.Uri = source;
                image.Relative = false;
                continue;
            }
            var relative = Path.Combine("recursos", "mgt", Path.GetFileName(source));
            var destination = Path.Combine(ProjectStorage.GetDataDirectory(targetPath), relative);
            if (!string.Equals(source, destination, StringComparison.OrdinalIgnoreCase) &&
                (!File.Exists(destination) || !HasExpectedContent(destination, image.Id)))
                ProjectStorage.CopyResourceTransactional(source, destination);
            image.Uri = relative;
            image.Relative = true;
        }
    }

    internal static HashSet<string> ReferencedIds(Project project)
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var sequence in project.Sequences) Collect(sequence.Clips);
        return used;

        void Collect(IEnumerable<Clip> clips)
        {
            foreach (var clip in clips)
            {
                foreach (var value in clip.MgtOverrides.Values)
                    if (TryGetImage(value, out var id, out _)) used.Add(id);
                if (clip.NestedContent is { } nested) Collect(nested.Clips);
            }
        }
    }

    private static string Resolve(EffectResource resource, string? projectPath) =>
        resource.Relative && projectPath != null
            ? Path.Combine(ProjectStorage.GetDataDirectory(projectPath), resource.Uri)
            : resource.Uri;

    private static bool HasExpectedContent(string path, string id)
    {
        using var file = File.OpenRead(path);
        return file.Length is > 0 and <= MaxBytes &&
            id == "mgt-image-" + Convert.ToHexString(SHA256.HashData(file));
    }

    private static string ImageId(byte[] bytes) => "mgt-image-" + Convert.ToHexString(SHA256.HashData(bytes));

    private static byte[] ReadImageFile(string path)
    {
        using var file = File.OpenRead(path);
        if (file.Length is <= 0 or > MaxBytes)
            throw new InvalidDataException("La imagen debe pesar entre 1 byte y 10 MB.");
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        return bytes;
    }
}

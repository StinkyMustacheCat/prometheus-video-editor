using System.Text.Json;
using Prometheus.Client.Services;
using Prometheus.Core.Model;
using Prometheus.Core.Storage;
using SkiaSharp;

namespace Prometheus.UnitTests;

public sealed class MgtImageStoreTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("prometheus-mgt-image-").FullName;

    [Fact]
    public void SavedCopyUsesItsOwnImageSidecarAndOmitsUnusedImports()
    {
        var first = Path.Combine(_root, "first.pthproj");
        var second = Path.Combine(_root, "second.pthproj");
        var path = Path.Combine(_root, "image.png");
        using var bitmap = new SKBitmap(12, 6);
        bitmap.Erase(SKColors.Transparent);
        bitmap.SetPixel(0, 0, SKColors.CornflowerBlue);
        using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(path, encoded.ToArray());
        var image = MgtImageStore.Import(path, first);
        var original = image.Uri;
        File.Delete(path);

        var project = ProjectStore.CreateNew();
        var clip = new Clip();
        project.ActiveSequence!.Clips.Add(clip);
        project.EffectResources.Add(image);
        project.EffectResources.Add(new EffectResource { Kind = MgtImageStore.Kind, Uri = "unused.png" });
        clip.MgtOverrides["photo"] = JsonSerializer.SerializeToElement(new { image_resource = image.Id, name = "image.png" });
        clip.MgtOverrides["other"] = JsonSerializer.SerializeToElement("embedded-image");

        MgtImageStore.CopyReferenced(project, first, second);
        Assert.True(Assert.Single(project.EffectResources).Relative);
        MgtImageStore.Open(project, second);
        var binding = Assert.Single(MgtImageStore.Bindings(project, clip.MgtOverrides, second)!);
        Assert.Equal(image.Id, binding.Key);
        Assert.NotEqual(original, binding.Value);
        Assert.Equal(File.ReadAllBytes(original), File.ReadAllBytes(binding.Value));
        Assert.StartsWith("data:image/png;base64,", MgtImageStore.DataUrl(image.Id, binding.Value));
    }

    [Fact]
    public void PreparedImageDoesNotCreateAProjectFileAndRejectsChangedContentOnImport()
    {
        var source = Path.Combine(_root, "source.png");
        var projectPath = Path.Combine(_root, "test.pthproj");
        using var bitmap = new SKBitmap(12, 6);
        using (var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100))
            File.WriteAllBytes(source, encoded.ToArray());

        var prepared = MgtImageStore.Prepare(source);
        Assert.False(Directory.Exists(ProjectStorage.GetDataDirectory(projectPath)));
        bitmap.Erase(SKColors.DarkCyan);
        using (var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100))
            File.WriteAllBytes(source, encoded.ToArray());

        Assert.Throws<InvalidDataException>(() => MgtImageStore.Import(prepared, projectPath));
        Assert.False(Directory.Exists(ProjectStorage.GetDataDirectory(projectPath)));
    }

    [Fact]
    public void CorruptFileIsRejectedBeforeCreatingProjectImages()
    {
        var path = Path.Combine(_root, "corrupt.png");
        File.WriteAllText(path, "not an image");
        var projectPath = Path.Combine(_root, "test.pthproj");
        Assert.Throws<InvalidDataException>(() => MgtImageStore.Import(path, projectPath));
        Assert.False(Directory.Exists(ProjectStorage.GetDataDirectory(projectPath)));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}

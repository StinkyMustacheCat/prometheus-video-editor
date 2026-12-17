using Prometheus.Client.Services;
using Prometheus.Core.Model;
using Prometheus.Core.Primitives;
using Prometheus.Core.Storage;
using Prometheus.Core.Timeline;
using Prometheus.Core.Undo;
using SkiaSharp;

namespace Prometheus.UnitTests;

public class TitleAndSolidGeneratorTests
{
    [Fact]
    public void ChangingExistingTitleKeepsItsTimingAndLeavesTheDuplicateUntouched()
    {
        var project = ProjectStore.CreateNew();
        var sequence = project.ActiveSequence!;
        var clip = TitlePlacement.Add(project, 2, new TitleBox(.36, .63, .4), "Toma inicial");
        var asset = project.Assets.Single(a => a.Id == clip.AssetId);
        asset.TextOverlay!.FontFamily = "Georgia";
        var (duplicateId, _) = ImportPlacement.PlaceAsset(project, asset.Id, clip.TrackId, 8);
        var undo = new UndoRedoManager(project);
        undo.Commit(candidate =>
        {
            var target = candidate.ActiveSequence!.Clips.Single(c => c.Id == clip.Id);
            var text = candidate.Assets.Single(a => a.Id == target.AssetId).TextOverlay!;
            GeneratedText.UpdateClip(candidate, target, GeneratedText.WithContent(text, "Segunda línea\nCon acento"));
        }, "Editar título");
        var changed = undo.CurrentProject.ActiveSequence!.Clips.Single(c => c.Id == clip.Id);
        var editedText = undo.CurrentProject.Assets.Single(a => a.Id == changed.AssetId).TextOverlay!;
        Assert.NotEqual(asset.Id, changed.AssetId);
        Assert.Equal("Segunda línea\nCon acento", editedText.Content);
        Assert.Equal("Georgia", editedText.FontFamily);
        Assert.Equal(.63, editedText.PositionY);
        Assert.Equal(clip.TimelineStart, changed.TimelineStart);
        Assert.Equal(clip.Duration, changed.Duration);
        var untouched = undo.CurrentProject.ActiveSequence.Clips.Single(c => c.Id == duplicateId);
        Assert.Equal("Toma inicial", undo.CurrentProject.Assets.Single(a => a.Id == untouched.AssetId).TextOverlay!.Content);
        Assert.True(undo.Undo());
        Assert.Equal(asset.Id, undo.CurrentProject.ActiveSequence!.Clips.Single(c => c.Id == clip.Id).AssetId);
    }

    [Fact]
    public void SolidMediaRoundTripsAndResolvesAnOpaqueImageAtTheRequestedSize()
    {
        var project = ProjectStore.CreateNew();
        var sequence = project.ActiveSequence!;
        var solid = GeneratedSolidColor.Create("11aacc", sequence.Width, sequence.Height);
        project.Assets.Add(solid);
        var track = sequence.Tracks.First(t => t.Kind == "video");
        var (id, _) = ImportPlacement.PlaceAsset(project, solid.Id, track.Id, 1, selectedDuration: 1.5);
        var restored = ProjectStore.Deserialize(ProjectStore.Serialize(project));
        var restoredAsset = restored.Assets.Single();
        Assert.Equal("#11AACC", restoredAsset.SolidColor);
        Assert.Equal(1.5, restored.ActiveSequence!.Clips.Single(c => c.Id == id).Duration.Seconds);

        var path = TextMediaService.Resolve(restored, restoredAsset, 64, 36);
        using var bitmap = SKBitmap.Decode(path);
        Assert.Equal(64, bitmap.Width);
        Assert.Equal(36, bitmap.Height);
        Assert.Equal(new SKColor(17, 170, 204), bitmap.GetPixel(32, 18));
        GeneratedSolidColor.SetColor(restoredAsset, "#B52142");
        var changed = TextMediaService.Resolve(restored, restoredAsset, 64, 36);
        Assert.NotEqual(path, changed);
        using var updated = SKBitmap.Decode(changed);
        Assert.Equal(new SKColor(181, 33, 66), updated.GetPixel(0, 0));
    }

    [Fact]
    public void TitleHitBoundsFollowTheActualTextAndItsPosition()
    {
        var title = new TextOverlay { Content = "Título", PositionX = .7, PositionY = .25, FontSize = 80 };
        var bounds = TextMediaService.Bounds(title, 1920, 1080);
        Assert.True(bounds.Contains(1344, 270));
        Assert.False(bounds.Contains(200, 270));
        title.Content = "Título\nRenglón nuevo";
        Assert.True(TextMediaService.Bounds(title, 1920, 1080).Height > bounds.Height);
    }
}

using System.Linq;
using Prometheus.Core.Model;
using Prometheus.Core.Primitives;
using Prometheus.Core.Storage;
using Prometheus.Core.Timeline;
using Xunit;

namespace Prometheus.UnitTests;

public class SequenceCanvasTests
{
    [Fact]
    public void InitialSourceUsesPresentationDimensionsAndExactFpsAndPersistsDecision()
    {
        var project = ProjectStore.CreateNew();
        var sequence = project.ActiveSequence!;
        var asset = new Asset { Source = new MediaSource { Kind = "local" }, Streams =
        [
            new StreamInfo { Kind = "video", Width = 600, Height = 600, AttachedPicture = true },
            new StreamInfo { Kind = "video", Width = 1920, Height = 1080, DisplayRotation = 90,
                NominalFps = new Rational(30000, 1001) }
        ] };
        Assert.True(SourceCanvas.IsFirstVideo(project, sequence, asset.Id));
        var format = Assert.IsType<SourceCanvas>(SourceCanvas.Read(asset));
        Assert.False(format.Matches(sequence));
        format.Apply(sequence);
        var restored = ProjectStore.Clone(project);
        Assert.True(format.Matches(restored.ActiveSequence!));
        Assert.Equal((1080, 1920, new Rational(30000, 1001)), (sequence.Width, sequence.Height, sequence.Fps));
        Assert.False(SourceCanvas.IsFirstVideo(restored, restored.ActiveSequence!, asset.Id));
    }

    [Fact]
    public void ExistingVisualEditPreventsInitialSourceDecision()
    {
        var project = ProjectStore.CreateNew();
        var sequence = project.ActiveSequence!;
        sequence.Clips.Add(new Clip { AssetId = "existing",
            TrackId = sequence.Tracks.First(track => track.Kind == "video").Id });
        Assert.False(SourceCanvas.IsFirstVideo(project, sequence, "incoming"));
    }

    [Fact]
    public void CanvasChange_OffersFitWithoutChangingTimingOrAudio()
    {
        var project = ProjectStore.CreateNew();
        var sequence = project.ActiveSequence!;
        var video = new Clip { TrackId = sequence.Tracks.First(t => t.Kind == "video").Id, Visual = new ClipVisualState { Framing = "fill" } };
        var audio = new Clip { TrackId = sequence.Tracks.First(t => t.Kind == "audio").Id, Visual = new ClipVisualState { Framing = "width" } };
        sequence.Clips.Add(video);
        sequence.Clips.Add(audio);
        var originalFps = sequence.Fps;

        SequenceOperations.SetCanvas(project, sequence.Id, 1080, 1920, false);
        Assert.Equal("fill", video.Visual.Framing);
        Assert.Equal(originalFps, sequence.Fps);

        SequenceOperations.SetCanvas(project, sequence.Id, 1080, 1080, true);
        Assert.Equal("fit", video.Visual.Framing);
        Assert.Equal("width", audio.Visual.Framing);
        Assert.Equal(1080, sequence.Width);
        Assert.Equal(1080, sequence.Height);
    }
}

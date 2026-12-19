using Prometheus.Core.Model;
using Prometheus.Core.Primitives;

namespace Prometheus.Core.Timeline;

public readonly record struct SourceCanvas(int Width, int Height, Rational Fps)
{
    public static SourceCanvas? Read(Asset asset)
    {
        if (asset.Source.Kind is not ("local" or "web")) return null;
        var stream = asset.Streams.FirstOrDefault(stream => stream.Kind == "video" && !stream.AttachedPicture &&
            stream.Width != null && stream.Height != null && stream.NominalFps.Seconds > 0);
        if (stream == null) return null;
        var width = stream.Width!.Value;
        var height = stream.Height!.Value;
        if (stream.DisplayRotation is 90 or 270) (width, height) = (height, width);
        try { CanvasResolutions.ValidateDimensions(width, height); }
        catch (ArgumentException) { return null; }
        return new SourceCanvas(width, height, stream.NominalFps);
    }

    public static bool IsFirstVideo(Project project, Sequence sequence, string assetId) =>
        !sequence.InitialVideoCanvasDecided &&
        sequence.Clips.All(clip => clip.AssetId == assetId ||
            sequence.Tracks.Any(track => track.Id == clip.TrackId && track.Kind == "audio")) &&
        project.Assets.All(asset => asset.Id == assetId || Read(asset) == null);

    public bool Matches(Sequence sequence) =>
        Width == sequence.Width && Height == sequence.Height && Fps.Equals(sequence.Fps);

    public void Apply(Sequence sequence)
    {
        sequence.Width = Width;
        sequence.Height = Height;
        sequence.Fps = Fps;
        sequence.InitialVideoCanvasDecided = true;
    }
}

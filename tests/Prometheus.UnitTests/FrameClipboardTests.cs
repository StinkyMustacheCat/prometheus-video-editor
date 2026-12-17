using System.Buffers.Binary;
using Prometheus.Client.Services;
using SkiaSharp;

namespace Prometheus.UnitTests;

public class FrameClipboardTests
{
    [Fact]
    public void WindowsBitmapKeepsColorAndRowOrderWithTransparentPixelsOverBlack()
    {
        using var frame = new SKBitmap(new SKImageInfo(2, 2, SKColorType.Bgra8888, SKAlphaType.Premul));
        frame.SetPixel(0, 0, SKColors.Red);
        frame.SetPixel(1, 0, SKColors.Transparent);
        frame.SetPixel(0, 1, SKColors.Blue);
        frame.SetPixel(1, 1, SKColors.Lime.WithAlpha(128));

        var dib = FrameClipboard.EncodeDib(frame);

        Assert.Equal(40, BinaryPrimitives.ReadInt32LittleEndian(dib));
        Assert.Equal(2, BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(4)));
        Assert.Equal(2, BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(8)));
        Assert.Equal(32, BinaryPrimitives.ReadUInt16LittleEndian(dib.AsSpan(14)));
        Assert.Equal(new byte[] { 255, 0, 0, 0, 0, 128, 0, 0, 0, 0, 255, 0, 0, 0, 0, 0 }, dib[40..]);
    }
}

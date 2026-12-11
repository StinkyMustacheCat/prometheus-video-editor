using System;
using System.Linq;
using Prometheus.Core.Primitives;

namespace Prometheus.Core.Model;

public static class GeneratedSolidColor
{
    public static Asset Create(string color, int width, int height)
    {
        var id = Guid.NewGuid().ToString("N");
        var asset = new Asset
        {
            Id = id,
            Source = new MediaSource { Kind = "generated", Uri = "solid:" + id },
            RecommendedDuration = Rational.Time(5),
            Streams = [new StreamInfo { Id = Guid.NewGuid().ToString("N"), Kind = "image",
                Codec = "prometheus-solid", Width = width, Height = height }]
        };
        SetColor(asset, color);
        return asset;
    }

    public static void SetColor(Asset asset, string color)
    {
        color = Normalize(color);
        if (string.IsNullOrWhiteSpace(asset.Name) || asset.Name == "Color sólido · " + asset.SolidColor)
            asset.Name = "Color sólido · " + color;
        asset.SolidColor = color;
    }

    public static string Normalize(string color)
    {
        var hex = color.Trim();
        if (hex.StartsWith('#')) hex = hex[1..];
        if (hex.Length != 6 || !hex.All(Uri.IsHexDigit))
            throw new ArgumentException("Introduce un color #RRGGBB.");
        return "#" + hex.ToUpperInvariant();
    }
}

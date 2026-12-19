using System;

namespace Prometheus.Client.Services;

internal static class PreviewCacheBudget
{
    internal const long MiB = 1024L * 1024;

    // Reservations are lower-bound estimates of reusable storage, not total process memory.
    internal static long Limit(ulong usable, ulong available)
    {
        if (usable == 0) return 32 * MiB;
        var normal = Math.Min(256UL * (ulong)MiB, usable / 64);
        var remaining = available > 512UL * (ulong)MiB ? available - 512UL * (ulong)MiB : 0;
        return (long)Math.Min(normal, remaining / 4);
    }

    internal static long VideoBytes(int width, int height, int sourceWidth, int sourceHeight, bool software) =>
        (long)width * height * 4 + (long)sourceWidth * sourceHeight * (software ? 12 : 8);

    // The source preflight is conservative for native readers. Actual allocations
    // are checked again after construction, including software fallback readers.
    internal static long EstimateReader(int width, int height, int edge, bool mgt)
    {
        var scale = edge > 0 ? Math.Min(1.0, (double)edge / Math.Max(width, height)) : 1.0;
        var outputWidth = Math.Max(1, (int)Math.Round(width * scale));
        var outputHeight = Math.Max(1, (int)Math.Round(height * scale));
        return mgt ? MgtBytes(outputWidth, outputHeight) : VideoBytes(outputWidth, outputHeight, width, height, false);
    }

    internal static long MgtBytes(int width, int height) =>
        64 * MiB + (long)width * height * 8;
}

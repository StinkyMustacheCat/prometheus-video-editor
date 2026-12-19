using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Prometheus.Core.Model;
using SkiaSharp;

namespace Prometheus.Client.Services;

public sealed record ExportTimeRange(double StartSeconds, double EndSeconds)
{
    public double DurationSeconds => EndSeconds - StartSeconds;

    internal static ExportTimeRange Resolve(Sequence? sequence, bool marked, ExportTimeRange? custom = null) =>
        custom ?? (marked ? new(sequence?.MarkInSeconds ?? 0, sequence?.MarkOutSeconds ?? 0) :
            new(0, sequence?.DurationSeconds ?? 0));

    internal double FrameAt(double seconds, double fps)
    {
        if (!double.IsFinite(seconds) || seconds < StartSeconds || seconds > EndSeconds || DurationSeconds <= 0)
            throw new ArgumentException("El lector debe quedar dentro del rango de exportación.");
        var frame = Math.Floor(Math.Max(0, seconds - StartSeconds) * fps + 0.000001);
        var last = Math.Max(0, Math.Ceiling(DurationSeconds * fps - 0.000001) - 1);
        return StartSeconds + Math.Min(frame, last) / fps;
    }
}

internal sealed record ExportPreviewSource(Project Project, string? ProjectPath);

/// <summary>A low-resolution instance of the export compositor. One caller renders at a time.</summary>
internal sealed class ExportPreview : IDisposable
{
    private readonly GpuExportFrameRenderer _renderer;

    internal ExportPreview(ExportPreviewSource source)
    {
        var sequence = source.Project.ActiveSequence ?? throw new InvalidOperationException("No hay montaje activo.");
        var scale = Math.Min(1, 480d / Math.Max(sequence.Width, sequence.Height));
        var width = Math.Max(2, (int)Math.Round(sequence.Width * scale / 2) * 2);
        var height = Math.Max(2, (int)Math.Round(sequence.Height * scale / 2) * 2);
        var media = new ExportMediaPlan(source.Project, source.ProjectPath, 0, sequence.DurationSeconds,
            false, default, planAudio: false);
        _renderer = new(source.Project, source.ProjectPath, media, width, height);
    }

    internal async Task<SKBitmap> RenderAsync(double seconds, CancellationToken token)
    {
        await _renderer.RenderAsync(seconds, token);
        return _renderer.Readback();
    }

    internal static async Task<(int Width, int Height)> SaveAsync(ExportPreviewSource source, double seconds,
        string path, bool overwrite, CancellationToken token)
    {
        if (!Path.IsPathFullyQualified(path) || !Path.GetExtension(path).Equals(".png", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Indica una ruta absoluta .png.");
        return await Task.Run(async () =>
        {
            using var renderer = new ExportPreview(source);
            using var frame = await renderer.RenderAsync(seconds, token);
            using var image = SKImage.FromBitmap(frame);
            using var data = image.Encode(SKEncodedImageFormat.Png, 100)
                ?? throw new IOException("No se pudo codificar la vista previa.");
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllBytesAsync(temporary, data.ToArray(), token);
                token.ThrowIfCancellationRequested();
                File.Move(temporary, path, overwrite);
            }
            finally { File.Delete(temporary); }
            return (frame.Width, frame.Height);
        }, token);
    }

    public void Dispose() => _renderer.Dispose();
}

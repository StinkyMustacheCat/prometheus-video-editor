using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Prometheus.Core.Model;

namespace Prometheus.Client.Services;

internal sealed record PrerenderSettings(bool Enabled = true, int ShortEdge = 0, int VideoMbps = 0,
    ExportEncoder Encoder = ExportEncoder.Automatic, int DiskMiB = 4096, bool Automatic = true, int IdleSeconds = 5,
    ExportFormat Format = ExportFormat.Mp4, bool PausedForStorage = false)
{
    private static string FilePath => Environment.GetEnvironmentVariable("PROMETHEUS_PRERENDER_SETTINGS_PATH") ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Prometheus", "prerender.json");

    internal string FormatLabel => Format == ExportFormat.ProRes4444 ? "ProRes 4444" : "H.264";

    internal static PrerenderSettings Load()
    {
        try
        {
            var value = JsonSerializer.Deserialize<PrerenderSettings>(File.ReadAllText(FilePath));
            if (value != null && (value.ShortEdge == 0 || CanvasResolutions.Levels.Contains(value.ShortEdge)) &&
                value.VideoMbps is >= 0 and <= 100 && Enum.IsDefined(value.Encoder) &&
                value.DiskMiB is >= 128 and <= 32768 && value.IdleSeconds is >= 1 and <= 60 &&
                PrerenderPlan.Supports(value.Format))
                return value;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        return new();
    }

    internal void Save()
    {
        var path = FilePath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(this));
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    internal GpuExportOptions Options(Sequence sequence)
    {
        var size = ShortEdge == 0 ? (sequence.Width, sequence.Height) :
            CanvasResolutions.AtShortEdge(sequence.Width, sequence.Height, ShortEdge);
        var alpha = Format == ExportFormat.ProRes4444;
        var bitrate = alpha ? 0 : VideoMbps == 0 ? ExportPresentation.BalancedBitrate(size.Item1, size.Item2,
            sequence.Fps.Seconds, ExportFormat.Mp4) : VideoMbps;
        return new(false, bitrate, 192, Format, alpha ? ExportEncoder.Cpu : Encoder, Width: size.Item1, Height: size.Item2);
    }
}

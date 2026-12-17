using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Prometheus.Core.Model;

namespace Prometheus.Client.Services;

/// <summary>Disposable derivatives for the monitor. Never adds a project representation.</summary>
internal static class AlphaPreviewProxy
{
    private static readonly SemaphoreSlim Generator = new(1, 1);
    internal static readonly string Cache = Environment.GetEnvironmentVariable("PROMETHEUS_PREVIEW_PROXY_ROOT") ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Prometheus", "AlphaPreviewProxies");
    private static readonly TimeSpan ProcessTimeout = TimeSpan.FromHours(2);
    private const int LongEdge = 640;

    private sealed record Identity(string Path, long Length, long Created, long Modified);
    private sealed record StreamInfo(string? Codec, string? PixelFormat, int Width, int Height,
        long Origin, double Duration, bool SupportedColorAndOrientation);
    internal sealed record Update(string Stage, double? Fraction);
    internal sealed record Generated(string Path, int Width, int Height, long Frames);

    internal static bool IsCandidate(string? path) =>
        string.Equals(Path.GetExtension(path), ".mov", StringComparison.OrdinalIgnoreCase);

    internal static string? Original(Asset? asset)
    {
        if (asset?.Source.Kind != "local") return null;
        var path = asset.Representations.Find(r => r.Role == "original")?.Locator.Path ?? asset.Source.Uri;
        return IsCandidate(path) && File.Exists(path) ? path : null;
    }

    private static Identity ReadIdentity(string path)
    {
        var file = new FileInfo(path);
        return new(file.FullName, file.Length, file.CreationTimeUtc.Ticks, file.LastWriteTimeUtc.Ticks);
    }

    private static string CachePath(Identity identity)
    {
        var input = FormattableString.Invariant($"qtrle-640-v1\n{identity.Length}\n{identity.Created}\n{identity.Modified}\n{identity.Path}");
        return Path.Combine(Cache, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input))) + ".mov");
    }

    internal static string? Find(string original)
    {
        if (!IsCandidate(original)) return null;
        try
        {
            var proxy = CachePath(ReadIdentity(original));
            return File.Exists(proxy) ? proxy : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    internal static async Task<Generated> GenerateAsync(string original, IProgress<Update>? progress,
        CancellationToken cancellation)
    {
        if (!await Generator.WaitAsync(0, cancellation).ConfigureAwait(false))
            throw new InvalidOperationException("Ya hay un proxy con alfa en preparación.");
        try
        {
            return await Task.Run(() => BuildAsync(original, progress, cancellation), cancellation).ConfigureAwait(false);
        }
        finally { Generator.Release(); }
    }

    private static async Task<Generated> BuildAsync(string original, IProgress<Update>? progress,
        CancellationToken cancellation)
    {
        if (!IsCandidate(original)) throw new InvalidOperationException("Selecciona un MOV con alfa.");
        var identity = ReadIdentity(original);
        var target = CachePath(identity);
        progress?.Report(new("checking_source", null));
        var source = await ReadInfoAsync(identity.Path, cancellation).ConfigureAwait(false);
        if (!GpuVideoSurface.IsPackedMovAlpha(identity.Path, source.Codec, source.PixelFormat) ||
            !source.SupportedColorAndOrientation || source.Width <= 0 || source.Height <= 0)
            throw new InvalidOperationException("El original debe ser ProRes o QuickTime Animation MOV con alfa recto, SDR y sin rotación declarada.");

        var factor = Math.Min(1, LongEdge / (double)Math.Max(source.Width, source.Height));
        var width = Math.Max(1, (int)Math.Round(source.Width * factor));
        var height = Math.Max(1, (int)Math.Round(source.Height * factor));
        Directory.CreateDirectory(Cache);
        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            progress?.Report(new("encoding", 0));
            var encode = Command("ffmpeg", "-nostdin", "-v", "error", "-progress", "pipe:1",
                "-threads", "2", "-filter_threads", "2", "-copyts", "-noautorotate", "-i", identity.Path,
                "-map", "0:V:0", "-an", "-sn", "-dn", "-vf", $"scale={width}:{height}:flags=area,format=argb",
                "-c:v", "qtrle", "-threads:v", "2", "-pix_fmt", "argb", "-enc_time_base", "demux",
                "-fps_mode", "passthrough", "-avoid_negative_ts", "disabled", "-f", "mov", temporary);
            await RunAsync(encode, cancellation, line =>
            {
                const string key = "out_time_us=";
                if (source.Duration > 0 && line.StartsWith(key, StringComparison.Ordinal) &&
                    long.TryParse(line.AsSpan(key.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out var time))
                    progress?.Report(new("encoding", Math.Clamp((time - source.Origin) / (source.Duration * 1_000_000), 0, .95)));
            }).ConfigureAwait(false);

            progress?.Report(new("checking_timestamps", .96));
            var derivative = await ReadInfoAsync(temporary, cancellation).ConfigureAwait(false);
            var expected = await ReadTimestampsAsync(identity.Path, cancellation).ConfigureAwait(false);
            var actual = await ReadTimestampsAsync(temporary, cancellation).ConfigureAwait(false);
            if (derivative.Codec != "qtrle" || derivative.PixelFormat != "argb" ||
                derivative.Width != width || derivative.Height != height ||
                derivative.Origin != source.Origin || expected != actual)
                throw new InvalidOperationException("El proxy no conservó el alfa, el origen temporal o los tiempos del original.");

            cancellation.ThrowIfCancellationRequested();
            if (ReadIdentity(identity.Path) != identity)
                throw new IOException("El original cambió durante la generación. Genera el proxy de nuevo.");
            File.Move(temporary, target, overwrite: true);
            return new(target, width, height, actual.Count);
        }
        finally { File.Delete(temporary); }
    }

    private static async Task<StreamInfo> ReadInfoAsync(string path, CancellationToken cancellation)
    {
        var process = Command("ffprobe", "-v", "error", "-select_streams", "V:0", "-show_entries",
            "stream=codec_name,width,height,pix_fmt,alpha_mode,color_transfer:stream_side_data=rotation:stream_tags=rotate,alpha_mode:format=start_time,duration",
            "-of", "json", path);
        using var json = JsonDocument.Parse(await RunAsync(process, cancellation).ConfigureAwait(false));
        var streams = json.RootElement.GetProperty("streams");
        if (streams.GetArrayLength() != 1) throw new InvalidDataException("El archivo no contiene una pista visual.");
        var stream = streams[0];
        var format = json.RootElement.GetProperty("format");
        static string? Value(JsonElement e, string property) =>
            e.TryGetProperty(property, out var value) ? value.GetString() : null;
        var tags = stream.TryGetProperty("tags", out var tag) ? tag : stream;
        var alpha = Value(stream, "alpha_mode") ?? Value(tags, "alpha_mode");
        var colour = Value(stream, "color_transfer");
        var rotates = Value(tags, "rotate") is { } rotation && rotation != "0";
        if (stream.TryGetProperty("side_data_list", out var sides))
            foreach (var side in sides.EnumerateArray())
                rotates |= side.TryGetProperty("rotation", out var r) && r.GetDouble() != 0;
        var supported = !rotates && alpha is not "premultiplied" && colour is not ("arib-std-b67" or "smpte2084");
        var origin = Microseconds(Value(format, "start_time"));
        double.TryParse(Value(format, "duration"), NumberStyles.Float, CultureInfo.InvariantCulture, out var duration);
        return new(Value(stream, "codec_name"), Value(stream, "pix_fmt"), stream.GetProperty("width").GetInt32(),
            stream.GetProperty("height").GetInt32(), origin, duration, supported);
    }

    private static long Microseconds(string? value)
    {
        if (!decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            throw new InvalidDataException("El vídeo contiene un tiempo no verificable.");
        return decimal.ToInt64(decimal.Round(parsed * 1_000_000, 0, MidpointRounding.AwayFromZero));
    }

    private static async Task<(long Count, string Hash)> ReadTimestampsAsync(string path, CancellationToken cancellation)
    {
        // These two intra-frame formats supply presentation timestamps on their video packets.
        // Stream the digest rather than accumulating a list for an hours-long source.
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var count = 0L;
        var bytes = new byte[8];
        await RunAsync(Command("ffprobe", "-v", "error", "-select_streams", "V:0", "-show_entries",
            "packet=pts_time", "-of", "csv=p=0", path), cancellation, line =>
        {
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(bytes, Microseconds(line));
            digest.AppendData(bytes);
            count++;
        }).ConfigureAwait(false);
        if (count == 0) throw new InvalidDataException("El vídeo no contiene cuadros verificables.");
        return (count, Convert.ToHexString(digest.GetHashAndReset()));
    }

    private static ProcessStartInfo Command(string tool, params string[] arguments)
    {
        var start = new ProcessStartInfo(LocalMediaService.Tool(tool));
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        return start;
    }

    private static async Task<string> RunAsync(ProcessStartInfo command, CancellationToken cancellation,
        Action<string>? line = null)
    {
        var result = await ExternalProcess.RunAsync(command, ProcessTimeout, cancellation, line).ConfigureAwait(false);
        if (result.ExitCode != 0) throw new IOException(result.Error.Trim());
        return result.Output;
    }
}

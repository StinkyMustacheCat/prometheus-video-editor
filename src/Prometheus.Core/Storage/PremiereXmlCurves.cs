using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Prometheus.Core.Model;
using Prometheus.Core.Primitives;

namespace Prometheus.Core.Storage;

internal static class PremiereXmlCurves
{
    private const int MaxSamplesPerSegment = 4096;

    public static SortedDictionary<long, double> SampleTimes(IEnumerable<KeyframePoint[]> tracks, Rational rate,
        Rational origin, Rational duration, Rational timeScale, out bool spaced)
    {
        var times = new SortedDictionary<long, double>();
        var originFrame = PremiereXmlExport.Frames(origin, rate);
        var endFrame = PremiereXmlExport.Frames(origin + duration * timeScale, rate);
        spaced = false;
        foreach (var points in tracks)
        {
            foreach (var point in points)
            {
                var time = Math.Clamp(point.TimeSeconds, 0, duration.Seconds);
                times[ToFrame(time)] = time;
            }
            for (var i = 0; i + 1 < points.Length; i++)
            {
                var left = points[i];
                if (left.Interpolation == "linear") continue;
                var right = points[i + 1];
                if (left.TimeSeconds >= duration.Seconds || right.TimeSeconds <= 0) continue;

                var first = Math.Max(originFrame, ToFrame(left.TimeSeconds));
                var last = Math.Min(endFrame, ToFrame(right.TimeSeconds));
                var stride = Math.Max(1, (last - first + MaxSamplesPerSegment - 1) / MaxSamplesPerSegment);
                spaced |= stride > 1;
                for (var frame = first + stride; frame < last; frame += stride)
                    times.TryAdd(frame, Math.Clamp(((new Rational(frame, 1) / rate - origin) / timeScale).Seconds, 0, duration.Seconds));
            }
        }
        return times;

        long ToFrame(double time) => PremiereXmlExport.Frames(origin + Rational.Time(time) * timeScale, rate);
    }

    public static void PreserveOriginal(XElement parameter, IReadOnlyList<KeyframeTrack> tracks, Rational rate,
        Rational origin, bool sourceTime)
    {
        var hasCurve = tracks.Any(track => HasCurve(track.Points));
        if (!sourceTime && !hasCurve) return;
        parameter.Add(new XElement("appspecificdata", new XElement("appname", "Prometheus"),
            new XElement("appmanufacturer", "Prometheus"), new XElement("appversion", 1),
            new XElement("data", sourceTime ? new XElement("keyframetime", "source") : null,
                hasCurve ? new XElement("temporalcurves", new XAttribute("samples", Fingerprint(parameter, rate, origin)),
                    JsonSerializer.Serialize(tracks)) : null)));
    }

    public static bool UsesSourceTime(XElement parameter) => Metadata(parameter)?.Element("keyframetime")?.Value == "source";

    public static List<KeyframeTrack>? ReadOriginal(XElement parameter, Rational rate, Rational origin)
    {
        var data = Metadata(parameter)?.Element("temporalcurves");
        if (data == null || (string?)data.Attribute("samples") != Fingerprint(parameter, rate, origin)) return null;
        try
        {
            var tracks = JsonSerializer.Deserialize<List<KeyframeTrack>>(data.Value);
            if (tracks is not { Count: > 0 and <= 2 } || tracks.Any(track => track?.Points is not { Count: > 0 } ||
                track.Points.Any(point => point == null || !double.IsFinite(point.TimeSeconds) || !double.IsFinite(point.Value) ||
                    !KeyframeAnimation.Interpolations.Contains(point.Interpolation) ||
                    point.BezierX1 is < 0 or > 1 || point.BezierX2 is < 0 or > 1 ||
                    point.BezierY1 is < -2 or > 3 || point.BezierY2 is < -2 or > 3)))
                return null;
            return tracks;
        }
        catch (JsonException) { return null; }
    }

    public static bool HasCurve(IReadOnlyList<KeyframePoint> points) =>
        points.Take(Math.Max(0, points.Count - 1)).Any(point => point.Interpolation != "linear");

    private static XElement? Metadata(XElement parameter) => parameter.Elements("appspecificdata").FirstOrDefault(node =>
        node.Element("appname")?.Value == "Prometheus" && node.Element("appversion")?.Value == "1")?.Element("data");

    private static string Fingerprint(XElement parameter, Rational rate, Rational origin)
    {
        // Prefer the visible keys when an editor has changed them but retained the extension.
        var values = new XElement("values", parameter.Elements().Where(node => node.Name.LocalName is "parameterid" or "value" or "keyframe"));
        foreach (var indentation in values.DescendantNodes().OfType<XText>().Where(node => string.IsNullOrWhiteSpace(node.Value)).ToArray())
            indentation.Remove();
        var timing = FormattableString.Invariant($"{rate.N}/{rate.D} {PremiereXmlExport.Frames(origin, rate)}");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(timing + values.ToString(SaveOptions.DisableFormatting))));
    }
}

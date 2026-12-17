using System.Globalization;
using System.Xml.Linq;
using Prometheus.Core.Model;
using Prometheus.Core.Primitives;
using Prometheus.Core.Timeline;

namespace Prometheus.Core.Storage;

internal static class PremiereXmlAdjustments
{
    private const string X = "visual.position_x";
    private const string Y = "visual.position_y";
    private const string ScaleX = "visual.scale_x";
    private const string ScaleY = "visual.scale_y";
    private const string Rotation = "visual.rotation";
    private const string Opacity = "visual.opacity";

    public static void Read(XElement entry, Sequence sequence, StreamInfo stream, Rational keyRate,
        Rational keyOrigin, Clip clip, HashSet<string> warnings, bool fromPremiere)
    {
        var scale = Geometry(sequence, stream, "fit");
        foreach (var filter in entry.Elements("filter"))
        {
            if (!IsActiveFilter(filter) || PremiereXmlTimeRemap.IsTimeRemap(filter)) continue;
            var effect = filter.Element("effect");
            if (effect == null) continue;
            var id = effect.Element("effectid")?.Value;
            if (stream.Kind == "audio" && TryAudioLevel(filter, out var decibels))
            {
                clip.GainDb = decibels;
                continue;
            }
            if (stream.Kind is not ("video" or "image") || id is not ("basic" or "basicmotion" or "opacity"))
            {
                Warn(clip, effect.Element("name")?.Value ?? id ?? "Efecto", "requiere revisión", warnings);
                continue;
            }

            var parameters = effect.Elements("parameter").ToArray();
            var anchor = parameters.FirstOrDefault(parameter =>
                parameter.Element("parameterid")?.Value is "centerOffset" or "centeroffset")?.Element("value");
            var anchorX = Number(anchor?.Element("horiz")) ?? 0;
            var anchorY = Number(anchor?.Element("vert")) ?? 0;
            foreach (var parameter in parameters)
            {
                var name = parameter.Element("parameterid")?.Value;
                switch (name)
                {
                    case "center" when id != "opacity":
                        // Premiere writes position keys relative to the anchor when it exports xmeml.
                        var usesAnchorOffset = fromPremiere && (string?)parameter.Attribute("authoringApp") == "PremierePro";
                        ReadAxis(parameter, X, "Posición", "horiz", value => value / scale.PositionX,
                            value => clip.Visual.PositionX = value, usesAnchorOffset ? anchorX : 0);
                        ReadAxis(parameter, Y, "Posición", "vert", value => value / scale.PositionY,
                            value => clip.Visual.PositionY = value, usesAnchorOffset ? anchorY : 0);
                        break;
                    case "centeroffset" or "centerOffset" when id != "opacity":
                        clip.Visual.AnchorX = Math.Clamp(.5 + anchorX, 0, 1);
                        clip.Visual.AnchorY = Math.Clamp(.5 + anchorY, 0, 1);
                        if (parameter.Elements("keyframe").Any()) Warn(clip, "Anclaje", "se importó como valor fijo", warnings);
                        if (Math.Abs(anchorX) > .5 || Math.Abs(anchorY) > .5)
                            Warn(clip, "Anclaje", "se limitó al área del medio", warnings);
                        break;
                    case "scale" when id != "opacity":
                        ReadAxis(parameter, ScaleX, "Escala", null, ToScale, value => clip.Visual.ScaleX = value);
                        ReadAxis(parameter, ScaleY, "Escala", null, ToScale, value => clip.Visual.ScaleY = value);
                        break;
                    case "rotation" when id != "opacity":
                        ReadAxis(parameter, Rotation, "Rotación", null, value => value, value => clip.Visual.RotationDegrees = value);
                        break;
                    case "opacity":
                        ReadAxis(parameter, Opacity, "Opacidad", null, value => Math.Clamp(value / 100, 0, 1),
                            value => clip.Visual.Opacity = value);
                        break;
                    default:
                        if (parameter.Elements("keyframe").Any() || Number(parameter.Element("value")) != 0)
                            Warn(clip, parameter.Element("name")?.Value ?? name ?? "Movimiento", "requiere revisión", warnings);
                        break;
                }
            }
        }

        double ToScale(double value) => Math.Max(.01, value / (100 * scale.ScaleY));

        void ReadAxis(XElement parameter, string target, string label, string? axis,
            Func<double, double> convert, Action<double> set, double keyOffset = 0)
        {
            double? Value(XElement parent)
            {
                var node = parent.Element("value");
                return Number(axis == null ? node : node?.Element(axis));
            }

            var value = Value(parameter);
            if (value is { } fixedValue) set(convert(fixedValue));
            var sourceTime = axis != null && clip.Speed != Rational.One && PremiereXmlCurves.UsesSourceTime(parameter);
            var origin = sourceTime ? keyOrigin * clip.Speed : keyOrigin;
            var timeScale = sourceTime ? clip.Speed : Rational.One;
            if (PremiereXmlCurves.ReadOriginal(parameter, keyRate, origin) is { } originals)
            {
                if (originals.FirstOrDefault(track => track.Target == target) is { } original)
                    clip.KeyframeTracks.Add(original);
                return;
            }
            var valuesByFrame = new SortedDictionary<long, List<double>>();
            var declaredInterpolation = UsesCurve(parameter);
            foreach (var key in parameter.Elements("keyframe"))
            {
                if (!long.TryParse(key.Element("when")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var when) ||
                    Value(key) is not { } keyValue)
                {
                    Warn(clip, label, "contiene un fotograma clave ilegible", warnings);
                    continue;
                }
                declaredInterpolation |= UsesCurve(key);
                if (!valuesByFrame.TryGetValue(when, out var values)) valuesByFrame.Add(when, values = []);
                values.Add(convert(keyValue + keyOffset));
            }
            // Adobe represents fixed opacity with a redundant source-frame-zero key.
            if (fromPremiere && target == Opacity && value is { } opacity && valuesByFrame.Count == 1 &&
                valuesByFrame.TryGetValue(0, out var initial) && initial.Count == 1 && initial[0] == convert(opacity)) return;
            var points = new List<KeyframePoint>();
            var buckets = valuesByFrame.ToArray();
            for (var i = 0; i < buckets.Length; i++)
            {
                var (frame, values) = buckets[i];
                // Adobe can give all scalar keys in a slowed source frame the same XML timestamp.
                // A full bucket at an integer slowdown identifies one ordered value per timeline frame.
                var slowdown = clip.Speed.D;
                if (fromPremiere && axis == null && clip.Speed.N == 1 && slowdown > 1 &&
                    values.Count == slowdown && frame % slowdown == 0 && frame <= long.MaxValue - slowdown &&
                    (i + 1 == buckets.Length || (Int128)buckets[i + 1].Key - frame >= slowdown))
                {
                    warnings.Add("Premiere agrupó varias claves en un mismo fotograma de origen. Se recuperó su orden en el montaje.");
                    for (var offset = 0; offset < values.Count; offset++) AddPoint(frame + offset, values[offset]);
                }
                else
                {
                    if (values.Count > 1) Warn(clip, label, "varias claves comparten tiempo en el XML. Se conservó la última", warnings);
                    AddPoint(frame, values[^1]);
                }
            }

            void AddPoint(long frame, double pointValue) => points.Add(new KeyframePoint
            {
                TimeSeconds = ((new Rational(frame, 1) / keyRate - origin) / timeScale).Seconds, Value = pointValue
            });
            if (declaredInterpolation)
                Warn(clip, label, "la interpolación del XML se importó como claves lineales", warnings);
            else if (fromPremiere && points.Count > 1)
                warnings.Add("El XML de Premiere trae los valores de las claves. Las manijas Bézier que Premiere omite requieren revisión.");
            if (points.Count > 0) clip.KeyframeTracks.Add(new KeyframeTrack { Target = target, Points = points });
        }
    }

    public static IEnumerable<XElement> Write(Clip clip, Sequence sequence, StreamInfo stream, Rational keyOrigin, HashSet<string> warnings)
    {
        foreach (var effect in clip.Effects.Where(effect => effect.Enabled))
            Warn(clip, effect.EffectId, "requiere revisión", warnings);

        if (stream.Kind == "audio")
        {
            if (clip.Balance != 0) Warn(clip, "Balance", "requiere revisión", warnings);
            if (clip.GainDb != 0)
                yield return Filter("Audio Levels", "audiolevels", "audiolevels", "audio",
                    Parameter("level", "Level", Math.Pow(10, clip.GainDb / 20), []));
            yield break;
        }

        var supported = new[] { X, Y, ScaleX, ScaleY, Rotation, Opacity };
        foreach (var track in clip.KeyframeTracks.Where(track => track.Points.Count > 0))
        {
            var label = KeyframeAnimation.VisualTargets.GetValueOrDefault(track.Target) ?? track.Target;
            if (!supported.Contains(track.Target)) Warn(clip, label, "se exportó su valor fijo cuando es compatible", warnings);
        }

        var visual = clip.Visual;
        var scale = Geometry(sequence, stream, visual.Framing);
        if (visual.FlipX || visual.FlipY) Warn(clip, "Volteo", "requiere revisión", warnings);
        if (visual.BlendMode != "normal") Warn(clip, "Modo de fusión", "requiere revisión", warnings);
        if (DifferentScale(visual.ScaleX, visual.ScaleY)) WarnScale();
        var tracks = clip.KeyframeTracks.Where(track => track.Points.Count > 0).GroupBy(track => track.Target)
            .ToDictionary(group => group.Key, group => new KeyframeTrack { Target = group.Key,
                Points = group.First().Points.OrderBy(point => point.TimeSeconds).ToList() });
        var scaleValue = visual.ScaleY * 100 * scale.ScaleY;
        if (Math.Abs(scaleValue - 100) > 1e-9 || visual.RotationDegrees != 0 ||
            visual.AnchorX != .5 || visual.AnchorY != .5 || visual.PositionX != 0 || visual.PositionY != 0 ||
            tracks.Keys.Any(target => target is X or Y or ScaleX or ScaleY or Rotation))
            yield return Filter("Basic Motion", "basic", "motion", "video",
                AnimatedParameter("scale", "Scale", "Escala", scaleValue, time =>
                {
                    var y = At(ScaleY, time, visual.ScaleY);
                    if (DifferentScale(At(ScaleX, time, visual.ScaleX), y)) WarnScale();
                    return y * 100 * scale.ScaleY;
                }, ScaleX, ScaleY),
                AnimatedParameter("rotation", "Rotation", "Rotación", visual.RotationDegrees, t => At(Rotation, t, visual.RotationDegrees), Rotation),
                AnimatedParameter("center", "Center", "Posición", Coordinates(visual.PositionX * scale.PositionX, visual.PositionY * scale.PositionY),
                    t => Coordinates(At(X, t, visual.PositionX) * scale.PositionX, At(Y, t, visual.PositionY) * scale.PositionY), X, Y),
                Parameter("centerOffset", "Anchor Point", Coordinates(visual.AnchorX - .5, visual.AnchorY - .5), []));
        if (visual.Opacity != 1 || tracks.ContainsKey(Opacity))
            yield return Filter("Opacity", "opacity", "motion", "video", AnimatedParameter("opacity", "Opacity", "Opacidad",
                visual.Opacity * 100, t => Math.Clamp(At(Opacity, t, visual.Opacity), 0, 1) * 100, Opacity));

        double At(string target, double time, double fallback) =>
            tracks.TryGetValue(target, out var track) ? KeyframeAnimation.EvaluateLocal(track.Points, time) : fallback;
        bool DifferentScale(double x, double y) => Math.Abs(x * scale.ScaleX - y * scale.ScaleY) > 1e-8;
        void WarnScale() => Warn(clip, "Escala X/Y", "se exportó una escala uniforme a partir de la altura", warnings);

        XElement AnimatedParameter(string id, string title, string label, object fixedValue, Func<double, object> value,
            params string[] targets)
        {
            var animated = targets.Select(target => tracks.GetValueOrDefault(target)).OfType<KeyframeTrack>().ToArray();
            if (animated.Length == 0) return Parameter(id, title, fixedValue, []);
            // Premiere imports retimed position in source time. Its XML exporter uses retimed time for the same keys.
            var sourceTime = id == "center" && clip.Speed != Rational.One;
            var origin = sourceTime ? keyOrigin * clip.Speed : keyOrigin;
            var timeScale = sourceTime ? clip.Speed : Rational.One;
            var times = PremiereXmlCurves.SampleTimes(animated.Select(track => track.Points.ToArray()),
                sequence.Fps, origin, clip.Duration, timeScale, out var spaced);
            var keys = times.Select(sample => new XElement("keyframe",
                new XElement("when", sample.Key), new XElement("value", value(sample.Value))));
            var parameter = Parameter(id, title, fixedValue, keys);
            if (animated.Any(track => PremiereXmlCurves.HasCurve(track.Points)))
            {
                Warn(clip, label, spaced ? "la curva larga se aproximó con claves cada varios fotogramas" :
                    "la curva se exportó mediante claves lineales muestreadas para Premiere", warnings);
            }
            PremiereXmlCurves.PreserveOriginal(parameter, animated, sequence.Fps, origin, sourceTime);
            return parameter;
        }
    }

    public static bool TryAudioLevel(XElement filter, out double decibels)
    {
        decibels = 0;
        var effect = filter.Element("effect");
        if (effect?.Element("effectid")?.Value != "audiolevels") return false;
        var parameters = effect.Elements("parameter").ToArray();
        if (parameters.Length != 1 || parameters[0].Element("parameterid")?.Value != "level" ||
            parameters[0].Elements().Any(node => node.Name.LocalName is not ("parameterid" or "name" or "value" or "valuemin" or "valuemax")) ||
            Number(parameters[0].Element("value")) is not (>= 0 and var level)) return false;
        decibels = level == 0 ? -120 : Math.Max(-120, 20 * Math.Log10(level));
        return true;
    }

    public static bool IsActiveFilter(XElement filter)
    {
        static bool Is(XElement? node, string expected) => string.Equals(node?.Value.Trim(), expected, StringComparison.OrdinalIgnoreCase);
        return !Is(filter.Element("enabled"), "false") && !Is(filter.Element("effect")?.Element("pproBypass"), "true");
    }

    private static bool UsesCurve(XElement node) =>
        (node.Element("interpolation")?.Element("name")?.Value.ToLowerInvariant() is { } name && name != "linear") ||
        node.Elements().Any(item => item.Name.LocalName is "inbez" or "outbez" or "inscale" or "outscale");

    private static double? Number(XElement? node) =>
        double.TryParse(node?.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) &&
        double.IsFinite(value) ? value : null;

    internal static (double PositionX, double PositionY, double ScaleX, double ScaleY)
        Geometry(Sequence sequence, StreamInfo stream, string framing)
    {
        var width = stream.Width is > 0 ? stream.Width.Value : sequence.Width;
        var height = stream.Height is > 0 ? stream.Height.Value : sequence.Height;
        var box = PreviewGeometry.PlaceLayer(sequence.Width, sequence.Height, width, height, new ClipVisualState { Framing = framing });
        return ((double)sequence.Width / width, (double)sequence.Height / height, box.Width / width, box.Height / height);
    }

    private static XElement Filter(string name, string id, string type, string kind, params XElement[] parameters) =>
        new("filter", new XElement("effect", new XElement("name", name), new XElement("effectid", id),
            new XElement("effectcategory", type), new XElement("effecttype", type), new XElement("mediatype", kind), parameters));

    private static XElement Parameter(string id, string title, object value, IEnumerable<XElement> keys) =>
        new("parameter", new XAttribute("authoringApp", "PremierePro"), new XElement("parameterid", id),
            new XElement("name", title), new XElement("value", value), keys);

    private static XElement[] Coordinates(double x, double y) => [new("horiz", x), new("vert", y)];

    private static void Warn(Clip clip, string parameter, string message, HashSet<string> warnings) =>
        warnings.Add($"«{clip.Name}» · {parameter}: {message}.");
}

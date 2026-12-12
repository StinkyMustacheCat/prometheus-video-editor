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
        Clip clip, HashSet<string> warnings, bool fromPremiere)
    {
        var scale = Geometry(sequence, stream, "fit");
        foreach (var filter in entry.Elements("filter"))
        {
            if (!IsActiveFilter(filter)) continue;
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
            var keys = new SortedDictionary<long, KeyframePoint>();
            foreach (var key in parameter.Elements("keyframe"))
            {
                if (!long.TryParse(key.Element("when")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var when) ||
                    Value(key) is not { } keyValue)
                {
                    Warn(clip, label, "contiene un fotograma clave ilegible", warnings);
                    continue;
                }
                if (UsesCurve(parameter) || UsesCurve(key))
                    Warn(clip, label, "la curva se aproximó con fotogramas clave lineales", warnings);
                keys[when] = new KeyframePoint { TimeSeconds = (new Rational(when, 1) / keyRate - clip.SourceIn).Seconds,
                    Value = convert(keyValue + keyOffset) };
            }
            // Adobe represents fixed opacity with a redundant source-frame-zero key.
            if (fromPremiere && target == Opacity && value is { } opacity && keys.Count == 1 &&
                keys.TryGetValue(0, out var initial) && initial.Value == convert(opacity)) return;
            if (keys.Count > 0) clip.KeyframeTracks.Add(new KeyframeTrack { Target = target, Points = keys.Values.ToList() });
        }
    }

    public static IEnumerable<XElement> Write(Clip clip, Sequence sequence, StreamInfo stream, HashSet<string> warnings)
    {
        if (clip.Speed != Rational.One) Warn(clip, "Velocidad", "requiere revisión", warnings);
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
            else if (track.Points.Any(point => point.Interpolation != "linear"))
                Warn(clip, label, "la curva se aproximó con fotogramas clave lineales", warnings);
        }

        var visual = clip.Visual;
        var scale = Geometry(sequence, stream, visual.Framing);
        if (visual.FlipX || visual.FlipY) Warn(clip, "Volteo", "requiere revisión", warnings);
        if (visual.BlendMode != "normal") Warn(clip, "Modo de fusión", "requiere revisión", warnings);
        var scaleTimes = Times(clip, ScaleX, ScaleY);
        if (DifferentScale(visual.ScaleX, visual.ScaleY) || scaleTimes.Any(time =>
            DifferentScale(At(ScaleX, time, visual.ScaleX), At(ScaleY, time, visual.ScaleY))))
            Warn(clip, "Escala X/Y", "se exportó una escala uniforme a partir de la altura", warnings);

        var positionTimes = Times(clip, X, Y);
        var rotationTimes = Times(clip, Rotation);
        var opacityTimes = Times(clip, Opacity);
        var scaleValue = visual.ScaleY * 100 * scale.ScaleY;
        if (Math.Abs(scaleValue - 100) > 1e-9 || visual.RotationDegrees != 0 ||
            visual.AnchorX != .5 || visual.AnchorY != .5 || visual.PositionX != 0 || visual.PositionY != 0 ||
            positionTimes.Length + rotationTimes.Length + scaleTimes.Length > 0)
            yield return Filter("Basic Motion", "basic", "motion", "video",
                Parameter("scale", "Scale", scaleValue, KeyNodes(scaleTimes, t => At(ScaleY, t, visual.ScaleY) * 100 * scale.ScaleY)),
                Parameter("rotation", "Rotation", visual.RotationDegrees, KeyNodes(rotationTimes, t => At(Rotation, t, visual.RotationDegrees))),
                Parameter("center", "Center", Coordinates(visual.PositionX * scale.PositionX, visual.PositionY * scale.PositionY),
                    KeyNodes(positionTimes, t => Coordinates(At(X, t, visual.PositionX) * scale.PositionX,
                        At(Y, t, visual.PositionY) * scale.PositionY))),
                Parameter("centerOffset", "Anchor Point", Coordinates(visual.AnchorX - .5, visual.AnchorY - .5), []));
        if (visual.Opacity != 1 || opacityTimes.Length > 0)
            yield return Filter("Opacity", "opacity", "motion", "video",
                Parameter("opacity", "Opacity", visual.Opacity * 100, KeyNodes(opacityTimes, t => At(Opacity, t, visual.Opacity) * 100)));

        double At(string target, double time, double fallback) =>
            KeyframeAnimation.Evaluate(clip, target, clip.TimelineStart.Seconds + time, fallback);
        bool DifferentScale(double x, double y) => Math.Abs(x * scale.ScaleX - y * scale.ScaleY) > 1e-8;
        IEnumerable<XElement> KeyNodes(double[] times, Func<double, object> value) =>
            times.GroupBy(time => PremiereXmlExport.Frames(clip.SourceIn + Rational.Time(time), sequence.Fps))
                .Select(group => new XElement("keyframe", new XElement("when", group.Key), new XElement("value", value(group.Last()))));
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

    private static double[] Times(Clip clip, params string[] targets) =>
        clip.KeyframeTracks.Where(track => targets.Contains(track.Target)).SelectMany(track => track.Points)
            .Select(point => Math.Clamp(point.TimeSeconds, 0, clip.Duration.Seconds)).Distinct().Order().ToArray();

    private static bool UsesCurve(XElement node) =>
        (node.Element("interpolation")?.Element("name")?.Value.ToLowerInvariant() is { } name && name != "linear") ||
        node.Elements().Any(item => item.Name.LocalName is "inbez" or "outbez" or "inscale" or "outscale");

    private static double? Number(XElement? node) =>
        double.TryParse(node?.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) &&
        double.IsFinite(value) ? value : null;

    private static (double PositionX, double PositionY, double ScaleX, double ScaleY)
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

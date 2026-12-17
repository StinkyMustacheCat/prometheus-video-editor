using System.Globalization;
using System.Xml.Linq;
using Prometheus.Core.Model;
using Prometheus.Core.Primitives;

namespace Prometheus.Core.Storage;

internal static class PremiereNativeAdjustments
{
    public const string PositionX = "visual.position_x";
    public const string PositionY = "visual.position_y";
    public const string ScaleX = "visual.scale_x";
    public const string ScaleY = "visual.scale_y";
    public const string Rotation = "visual.rotation";
    public const string Opacity = "visual.opacity";
    public const long FixedTick = -91445760000000000;
    public const string MotionName = "AE.ADBE Motion";
    public const string OpacityName = "AE.ADBE Opacity";

    public const int BezierMode = 5;

    public readonly record struct Tangent(double Speed, double Influence);

    public readonly record struct Key(long Ticks, double X, double? Y = null, int Mode = 0,
        Tangent In = default, Tangent Out = default, (double X, double Y) SpatialIn = default, (double X, double Y) SpatialOut = default)
    {
        public string Serialize()
        {
            var value = Y is { } vertical ? FormattableString.Invariant($"{X:R}:{vertical:R}") :
                X.ToString("R", CultureInfo.InvariantCulture);
            return FormattableString.Invariant($"{Ticks},{value},{Mode},0,{In.Speed:R},{In.Influence:R},{Out.Speed:R},{Out.Influence:R}") +
                (Y.HasValue ? FormattableString.Invariant($",5,4,{SpatialIn.X:R},{SpatialIn.Y:R},{SpatialOut.X:R},{SpatialOut.Y:R}") : "");
        }
    }

    public static void Read(Clip clip, Sequence sequence, StreamInfo stream, bool fitted, XElement? chain,
        Func<XElement?, XElement?> resolve, HashSet<string> warnings)
    {
        var visual = clip.Visual;
        var fit = PremiereXmlAdjustments.Geometry(sequence, stream, "fit");
        var scaleX = fitted ? 100 : fit.ScaleX * 100;
        var scaleY = fitted ? 100 : fit.ScaleY * 100;
        if (stream.Kind != "audio")
        {
            visual.ScaleX = ToScale(100, scaleX);
            visual.ScaleY = ToScale(100, scaleY);
        }

        foreach (var componentRef in chain?.Element("ComponentChain")?.Element("Components")?.Elements("Component") ?? [])
        {
            var component = resolve(componentRef);
            var header = component?.Element("Component") ?? component?.Element("AudioComponent")?.Element("Component");
            if (header?.Element("Bypass")?.Value == "true") continue;
            var parameters = header?.Element("Params")?.Elements("Param").Select(resolve).OfType<XElement>().ToArray() ?? [];
            switch (component?.Element("MatchName")?.Value)
            {
                case MotionName:
                    var uniform = Param(4)?.Element("StartKeyframe")?.Value.Split(',').ElementAtOrDefault(1) != "false";
                    visual.ScaleLinked = uniform;
                    Axis(Param(1), PositionX, x => x - .5, value => visual.PositionX = value);
                    Axis(Param(1), PositionY, y => y - .5, value => visual.PositionY = value, vertical: true);
                    Axis(Param(uniform ? 2 : 3), ScaleX, value => ToScale(value, scaleX), value => visual.ScaleX = value);
                    Axis(Param(2), ScaleY, value => ToScale(value, scaleY), value => visual.ScaleY = value);
                    Axis(Param(5), Rotation, value => value, value => visual.RotationDegrees = value);
                    if (Fixed(Param(6)) is { Y: { } anchorY } anchor)
                    {
                        visual.AnchorX = anchor.X;
                        visual.AnchorY = anchorY;
                    }
                    if (Animated(Param(6)) || parameters.Any(p => ParameterId(p) >= 7 && (Animated(p) || Fixed(p)?.X != 0)))
                        Warn("El anclaje animado, el recorte o el filtro antiparpadeo requieren revisión");
                    break;
                case OpacityName:
                    Axis(Param(1), Opacity, value => Math.Clamp(value / 100, 0, 1), value => visual.Opacity = value);
                    if (parameters.Any(p => ParameterId(p) > 1 && Animated(p)) ||
                        Fixed(Param(2)) is { X: not 18 } || Fixed(Param(3)) is { X: not 0 })
                        Warn("El modo de fusión de Premiere requiere revisión");
                    break;
                default:
                    if (component?.Element("FilterMatchName")?.Value.StartsWith("Internal Volume ", StringComparison.Ordinal) == true)
                    {
                        var level = parameters.FirstOrDefault(p => p.Element("UnitsString")?.Value == "dB");
                        if (Fixed(level) is { X: >= 0 } gain)
                            clip.GainDb = gain.X == 0 ? -120 : Math.Max(-120, 20 * Math.Log10(gain.X));
                        if (Animated(level)) Warn("El volumen animado se importó con su valor fijo");
                    }
                    else
                        Warn("Un efecto de Premiere requiere revisión");
                    break;
            }

            XElement? Param(int id) => parameters.FirstOrDefault(parameter => ParameterId(parameter) == id);
        }

        void Axis(XElement? parameter, string target, Func<double, double> convert, Action<double> set, bool vertical = false)
        {
            if (parameter == null) return;
            if (Fixed(parameter) is { } original && (vertical ? original.Y : original.X) is { } initial)
                set(convert(initial));

            var keys = new SortedDictionary<long, Key>();
            foreach (var row in Rows(parameter))
            {
                if (ParseKey(row) is not { } key || (vertical && key.Y == null))
                {
                    Warn("Un fotograma clave de Premiere no se pudo leer");
                    continue;
                }
                keys[key.Ticks] = key;
            }
            if (keys.Count == 0) return;
            var ordered = keys.Values.ToArray();
            var points = new List<KeyframePoint>(ordered.Length);
            for (var i = 0; i < ordered.Length; i++)
            {
                var key = ordered[i];
                var point = new KeyframePoint
                {
                    TimeSeconds = (new Rational(key.Ticks, PremiereXmlExport.TicksPerSecond) - clip.SourceIn).Seconds /
                        clip.Speed.Seconds,
                    Value = convert(vertical ? key.Y!.Value : key.X)
                };
                if (i + 1 < ordered.Length)
                {
                    if (!PremiereNativeCurves.Read(key, ordered[i + 1], point))
                        Warn("Una interpolación temporal nativa requiere revisión y se importó lineal");
                    if (!vertical && !PremiereNativeCurves.Straight(key, ordered[i + 1]))
                        Warn("La trayectoria espacial de Premiere se importó en segmentos rectos");
                }
                points.Add(point);
            }
            clip.KeyframeTracks.Add(new KeyframeTrack { Target = target, Points = points });
        }

        void Warn(string message) => warnings.Add($"«{clip.Name}» · {message}.");
    }

    private static double ToScale(double value, double basis) => Math.Max(.01, value / basis);

    private static string[] Rows(XElement? parameter) =>
        parameter?.Element("Keyframes")?.Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
    private static bool Animated(XElement? parameter) => !string.IsNullOrWhiteSpace(parameter?.Element("Keyframes")?.Value);
    private static int? ParameterId(XElement parameter) =>
        int.TryParse(parameter.Element("ParameterID")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ? id : null;

    private static Key? Fixed(XElement? parameter) =>
        ParseKey(parameter?.Element("StartKeyframe")?.Value) ??
        (Number(parameter?.Element("CurrentValue")?.Value) is { } value ? new Key(FixedTick, value) : null);

    private static Key? ParseKey(string? row)
    {
        var columns = row?.Split(',');
        if (columns is not { Length: >= 3 } || !long.TryParse(columns[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var time) ||
            !int.TryParse(columns[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var mode))
            return null;
        var values = columns[1].Split(':');
        if (Number(values[0]) is not { } x || values.Length > 2) return null;
        var y = values.Length == 2 ? Number(values[1]) : null;
        if (values.Length == 2 && y == null) return null;
        var incoming = new Tangent(Field(4), Field(5));
        var outgoing = new Tangent(Field(6), Field(7));
        return new Key(time, x, y, mode, incoming, outgoing, (Field(10), Field(11)), (Field(12), Field(13)));

        double Field(int i) => i < columns.Length ? Number(columns[i]) ?? 0 : 0;
    }

    private static double? Number(string? value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed) ? parsed : null;
}

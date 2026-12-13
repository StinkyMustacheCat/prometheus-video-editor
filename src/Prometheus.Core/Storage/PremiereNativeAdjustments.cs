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

    public readonly record struct Key(long Ticks, double X, double? Y = null, int Mode = 0)
    {
        public string Serialize()
        {
            var value = Y is { } vertical ? FormattableString.Invariant($"{X:R}:{vertical:R}") :
                X.ToString("R", CultureInfo.InvariantCulture);
            var tangents = Ticks == FixedTick ? "0,0,0,0" : "0,0.16666666666666666,0,0.16666666666666666";
            return FormattableString.Invariant($"{Ticks},{value},{Mode},0,{tangents}") + (Y.HasValue ? ",5,4,0,0,0,0" : "");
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

            var points = new SortedDictionary<long, KeyframePoint>();
            foreach (var row in Rows(parameter))
            {
                if (ParseKey(row) is not { } key || (vertical ? key.Y : key.X) is not { } value)
                {
                    Warn("Un fotograma clave de Premiere no se pudo leer");
                    continue;
                }
                if (key.Mode != 0) Warn("La interpolación nativa se importó con claves lineales");
                points[key.Ticks] = new KeyframePoint
                {
                    TimeSeconds = (key.Ticks / (double)PremiereXmlExport.TicksPerSecond - clip.SourceIn.Seconds) / clip.Speed.Seconds,
                    Value = convert(value)
                };
            }
            if (points.Count > 0) clip.KeyframeTracks.Add(new KeyframeTrack { Target = target, Points = points.Values.ToList() });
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
        return values.Length == 2 && y == null ? null : new Key(time, x, y, mode);
    }

    private static double? Number(string? value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed) ? parsed : null;
}

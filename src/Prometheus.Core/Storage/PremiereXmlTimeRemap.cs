using System.Globalization;
using System.Xml.Linq;
using Prometheus.Core.Primitives;

namespace Prometheus.Core.Storage;

/// <summary>Converts between source time and the retimed coordinates used by Premiere XML.</summary>
internal static class PremiereXmlTimeRemap
{
    public static bool IsTimeRemap(XElement filter) => filter.Element("effect")?.Element("effectid")?.Value == "timeremap";

    public static Rational Read(XElement entry, string name, Rational rate, HashSet<string> warnings, out Rational? sourceIn, out bool exactSourceIn)
    {
        sourceIn = null;
        exactSourceIn = false;
        var filters = entry.Elements("filter").Where(filter => IsTimeRemap(filter) && PremiereXmlAdjustments.IsActiveFilter(filter)).ToArray();
        if (filters.Length == 0) return Rational.One;
        if (filters.Length != 1 || !TryReadConstant(filters[0], out var speed))
        {
            warnings.Add($"«{name}» usa una velocidad que requiere revisión. Se importó a velocidad normal.");
            return Rational.One;
        }

        var graph = Parameter(filters[0], "graphdict");
        var first = graph?.Elements("keyframe").FirstOrDefault(key => IsTrue(key.Element("speedkfin")));
        if (TryReadDecimal(first?.Element("value"), out var sourceFrame) && sourceFrame >= 0)
            sourceIn = AsRat(sourceFrame) / rate;
        var original = graph?.Elements("appspecificdata").FirstOrDefault(node =>
            node.Element("appname")?.Value == "Prometheus")?.Element("data")?.Element("sourceinticks");
        if (long.TryParse(original?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) &&
            original?.Attribute("aligned")?.Value == entry.Element("pproTicksIn")?.Value)
        {
            sourceIn = new Rational(ticks, PremiereXmlExport.TicksPerSecond);
            exactSourceIn = true;
        }
        if (IsTrue(Parameter(filters[0], "frameblending")?.Element("value")))
            warnings.Add($"«{name}» conserva su velocidad. La mezcla de fotogramas requiere revisión.");
        return speed;
    }

    public static bool TryReadConstant(XElement filter, out Rational speed)
    {
        speed = Rational.One;
        if (!IsTimeRemap(filter) || !IsFalseOrMissing(Parameter(filter, "variablespeed")?.Element("value")) ||
            !IsFalseOrMissing(Parameter(filter, "reverse")?.Element("value")) ||
            !TryReadDecimal(Parameter(filter, "speed")?.Element("value"), out var percent) ||
            percent is <= 0 or > 100000)
            return false;
        speed = AsRat(percent) / new Rational(100, 1);
        return speed.N > 0;
    }

    public static long RetimedIn(Rational sourceIn, Rational rate, Rational speed)
    {
        var position = sourceIn * rate / speed;
        // Keep the initial source frame non-negative when a trim falls between retimed frames.
        return position.N / position.D;
    }

    public static XElement Write(Rational speed, long sourceInTicks, long alignedInTicks, long retimedIn,
        long retimedOut, long retimedDuration, string kind)
    {
        var ratio = (decimal)speed.N / speed.D;
        // Premiere derives the rate from the virtual graph's endpoint. An offset changes the rate.
        var graph = Value("graphdict", 0, 0, retimedDuration * ratio);
        if (retimedIn != 0) graph.Add(Key(0, 0, "speedkfstart"));
        graph.Add(Key(retimedIn, retimedIn * ratio, "speedkfin"), Key(retimedOut, retimedOut * ratio, "speedkfout"));
        if (retimedDuration > retimedOut)
            graph.Add(Key(retimedDuration, retimedDuration * ratio, "speedkfend"));
        graph.Add(new XElement("interpolation", new XElement("name", "FCPCurve")));
        if (sourceInTicks != alignedInTicks)
            graph.Add(new XElement("appspecificdata", new XElement("appname", "Prometheus"),
                new XElement("appmanufacturer", "Prometheus"), new XElement("appversion", 1),
                new XElement("data", new XElement("sourceinticks", new XAttribute("aligned", alignedInTicks), sourceInTicks))));

        return new XElement("filter", new XElement("effect", new XElement("name", "Time Remap"),
            new XElement("effectid", "timeremap"), new XElement("effectcategory", "motion"),
            new XElement("effecttype", "motion"), new XElement("mediatype", kind),
            Value("variablespeed", 0, 0, 1), Value("speed", ratio * 100, -100000, 100000),
            Value("reverse", "FALSE"), Value("frameblending", "FALSE"), graph));
    }

    private static XElement Value(string id, object value, decimal? min = null, decimal? max = null) =>
        new("parameter", new XAttribute("authoringApp", "PremierePro"), new XElement("parameterid", id),
            new XElement("name", id), min == null ? null : new XElement("valuemin", min.Value),
            max == null ? null : new XElement("valuemax", max.Value), new XElement("value", value));

    private static XElement Key(long when, decimal frame, string flag) => new("keyframe",
        new XElement("when", when), new XElement("value", frame), new XElement("speedvirtualkf", "TRUE"),
        new XElement(flag, "TRUE"));

    private static XElement? Parameter(XElement filter, string id) => filter.Element("effect")?.Elements("parameter")
        .FirstOrDefault(parameter => parameter.Element("parameterid")?.Value == id);
    private static bool IsTrue(XElement? node) => node?.Value.Trim().ToUpperInvariant() is "TRUE" or "1";
    private static bool IsFalseOrMissing(XElement? node) => node?.Value.Trim().ToUpperInvariant() is null or "FALSE" or "0";

    private static bool TryReadDecimal(XElement? node, out decimal value) =>
        decimal.TryParse(node?.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
        value is >= -1000000000 and <= 1000000000;

    private static Rational AsRat(decimal value) => new((long)Math.Round(value * 1000000), 1000000);
}

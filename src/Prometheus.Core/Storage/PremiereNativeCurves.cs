using Prometheus.Core.Model;
using static Prometheus.Core.Storage.PremiereNativeAdjustments;

namespace Prometheus.Core.Storage;

internal static class PremiereNativeCurves
{
    private const double Epsilon = 1e-8;
    private const double LinearInfluence = 1d / 3;

    public readonly record struct Handles(double X1, double Y1, double X2, double Y2)
    {
        public bool Linear => X1 == Y1 && X2 == Y2;
        public bool Representable => X1 is >= 0 and <= 1 && X2 is >= 0 and <= 1 &&
            Y1 is >= -2 and <= 3 && Y2 is >= -2 and <= 3 &&
            (X1 > Epsilon || Math.Abs(Y1) <= Epsilon) &&
            (1 - X2 > Epsilon || Math.Abs(1 - Y2) <= Epsilon);

        public static Handles? Of(KeyframePoint point) => point.Interpolation switch
        {
            "linear" => new(LinearInfluence, LinearInfluence, 1 - LinearInfluence, 1 - LinearInfluence),
            "bezier" => new(point.BezierX1, point.BezierY1, point.BezierX2, point.BezierY2),
            "ease" or "smooth" => new(LinearInfluence, 0, 1 - LinearInfluence, 1),
            "ease-in" => new(.42, 0, 1, 1),
            "ease-out" => new(0, 0, .58, 1),
            _ => null
        };
    }

    public static Key[]? Write(Key[] keys, IReadOnlyList<Handles?> handles)
    {
        for (var i = 0; i + 1 < keys.Length; i++)
        {
            if (handles[i] is not { Representable: true } handle) return null;
            var left = keys[i];
            var right = keys[i + 1];
            if (right.Ticks <= left.Ticks) return null;
            var slope = Delta(left, right) / Seconds(left, right);
            var outgoing = new Tangent(handle.X1 > Epsilon ? slope * handle.Y1 / handle.X1 : 0, handle.X1);
            var incoming = new Tangent(1 - handle.X2 > Epsilon ? slope * (1 - handle.Y2) / (1 - handle.X2) : 0, 1 - handle.X2);
            keys[i] = left with { Mode = handle.Linear ? left.Mode : BezierMode, Out = outgoing };
            keys[i + 1] = right with { Mode = handle.Linear ? right.Mode : BezierMode, In = incoming };
        }
        return keys;
    }

    public static bool Read(Key left, Key right, KeyframePoint point)
    {
        if (left.Mode == 0 && right.Mode == 0) return true;
        if (left.Mode is not (0 or BezierMode) || right.Mode is not (0 or BezierMode)) return false;
        var delta = Delta(left, right);
        if (Math.Abs(delta) < Epsilon) return true;
        var slope = delta / Seconds(left, right);
        // A linear side has a secant slope even when the other side of the interval is curved.
        var outgoing = left.Mode == 0 ? LinearSide(left.Out, slope) : left.Out;
        var incoming = right.Mode == 0 ? LinearSide(right.In, slope) : right.In;
        var x1 = outgoing.Influence;
        var x2 = 1 - incoming.Influence;
        var y1 = x1 * outgoing.Speed / slope;
        var y2 = 1 - (1 - x2) * incoming.Speed / slope;
        if (new Handles(x1, y1, x2, y2) is not { Representable: true }) return false;
        point.Interpolation = "bezier";
        point.BezierX1 = x1;
        point.BezierY1 = y1;
        point.BezierX2 = x2;
        point.BezierY2 = y2;
        return true;
    }

    public static bool Straight(Key left, Key right)
    {
        if (left.Y is not { } y1 || right.Y is not { } y2) return true;
        var dx = right.X - left.X;
        var dy = y2 - y1;
        return OnSegment(left.SpatialOut, 1) && OnSegment(right.SpatialIn, -1);

        bool OnSegment((double X, double Y) direction, int sign)
        {
            if (Math.Abs(direction.X) < Epsilon && Math.Abs(direction.Y) < Epsilon) return true;
            var length = dx * dx + dy * dy;
            if (length < Epsilon * Epsilon) return false;
            var dot = (direction.X * dx + direction.Y * dy) * sign;
            return Math.Abs(direction.X * dy - direction.Y * dx) <= Epsilon &&
                dot >= -Epsilon && dot <= length + Epsilon;
        }
    }

    private static Tangent LinearSide(Tangent tangent, double slope) =>
        new(slope, tangent.Influence is > 0 and <= 1 ? tangent.Influence : LinearInfluence);

    private static double Seconds(Key left, Key right) =>
        ((double)right.Ticks - left.Ticks) / PremiereXmlExport.TicksPerSecond;

    private static double Delta(Key left, Key right)
    {
        var horizontal = right.X - left.X;
        if (left.Y is not { } start || right.Y is not { } end) return horizontal;
        var vertical = end - start;
        return Math.Sqrt(horizontal * horizontal + vertical * vertical);
    }
}

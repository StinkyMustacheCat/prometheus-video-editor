using System.Xml.Linq;
using Prometheus.Core.Model;
using Prometheus.Core.Primitives;
using static Prometheus.Core.Storage.PremiereNativeAdjustments;

namespace Prometheus.Core.Storage;

public static partial class PremiereProjectExport
{
    private sealed partial class Writer
    {
        private const string NumberParamClass = "fe47129e-6c94-4fc0-95d5-c056a517aaf3";
        private const string PointParamClass = "ca81d347-309b-44d2-acc7-1c572efb973c";

        private XElement VideoChain(Sequence montage, Clip clip, StreamInfo stream, bool fitted)
        {
            var visual = clip.Visual;
            var geometry = PremiereXmlAdjustments.Geometry(montage, stream, visual.Framing);
            var scaleX = 100 * (fitted ? 1 : geometry.ScaleX);
            var scaleY = 100 * (fitted ? 1 : geometry.ScaleY);
            var tracks = clip.KeyframeTracks.Where(track => track.Points.Count > 0).GroupBy(track => track.Target)
                .ToDictionary(group => group.Key, group => group.First().Points.OrderBy(point => point.TimeSeconds).ToArray());
            var supported = new HashSet<string>([PositionX, PositionY, ScaleX, ScaleY, Rotation, Opacity]);
            foreach (var target in tracks.Keys)
            {
                if (!supported.Contains(target))
                    Warnings.Add($"«{clip.Name}» · {target} requiere revisión en Premiere.");
            }
            var opacity = visual.Opacity != 1 || tracks.ContainsKey(Opacity);
            var motion = visual.PositionX != 0 || visual.PositionY != 0 || visual.RotationDegrees != 0 ||
                visual.AnchorX != .5 || visual.AnchorY != .5 || visual.ScaleX * scaleX != 100 || visual.ScaleY * scaleY != 100 ||
                tracks.Keys.Any(target => target != Opacity && supported.Contains(target));
            var components = new List<XElement>();
            if (opacity) components.Add(VideoComponent("Opacity", OpacityName, 2,
                Num(1, "Opacity", visual.Opacity * 100, 0, 100, MotionKeys(Opacity, visual.Opacity, x => x * 100)),
                FixedParam("6e02e8bb-2569-46b2-8ab1-4ab11c43e9c8", 2, "Blend Mode", 10, "18", 0, 26, true),
                FixedParam("6e02e8bb-2569-46b2-8ab1-4ab11c43e9c8", 3, "Blend Mode", 7, "0", 0, 31, true)));

            if (motion)
            {
                var horizontal = tracks.GetValueOrDefault(PositionX) ?? [];
                var vertical = tracks.GetValueOrDefault(PositionY) ?? [];
                var positions = PositionKeys(horizontal, vertical);
                var scaledX = visual.ScaleX * scaleX;
                var scaledY = visual.ScaleY * scaleY;
                var keysX = MotionKeys(ScaleX, visual.ScaleX, x => x * scaleX);
                var keysY = MotionKeys(ScaleY, visual.ScaleY, y => y * scaleY);
                var uniform = scaledX == scaledY && keysX.SequenceEqual(keysY);
                components.Add(VideoComponent("Motion", MotionName, 1,
                    Point(1, "Position", .5 + visual.PositionX, .5 + visual.PositionY, positions),
                    Num(2, "Scale", scaledY, 0, 10000, keysY, zoom: true),
                    Num(3, "Scale Width", scaledX, 0, 10000, uniform ? [] : keysX, zoom: true),
                    FixedParam("cc12343e-f113-4d3b-ae05-b287db77d461", 4, " ", 4, uniform ? "true" : "false", false, true),
                    Num(5, "Rotation", visual.RotationDegrees, -32768, 32767,
                        MotionKeys(Rotation, visual.RotationDegrees, value => value), controlType: 3),
                    Point(6, "Anchor Point", visual.AnchorX, visual.AnchorY, []),
                    FixedParam("a4ff2d6e-7ac2-44f8-9d52-17d9ca50e542", 7, "Anti-flicker Filter", 8, "0", 0, 1),
                    Num(8, "Crop Left", 0, 0, 100, []), Num(9, "Crop Top", 0, 0, 100, []),
                    Num(10, "Crop Right", 0, 0, 100, []), Num(11, "Crop Bottom", 0, 0, 100, [])));
            }

            return Object("VideoComponentChain", "0970e08a-f58f-4108-b29a-1a717b8e12e2", 3,
                !motion ? E("DefaultMotion", true) : null, !opacity ? E("DefaultOpacity", true) : null,
                E("DefaultMotionComponentID", 1), E("DefaultOpacityComponentID", 2),
                V("ComponentChain", 3, components.Count > 0 ? Refs("Components", "Component", components) : null));

            double ValueAt(string target, double time, double fallback) =>
                tracks.TryGetValue(target, out var track) ? KeyframeAnimation.EvaluateLocal(track, time) : fallback;
            IEnumerable<double> KeyTimes(params string[] targets) =>
                targets.SelectMany(target => tracks.TryGetValue(target, out var keys) ? keys : []).Select(key => key.TimeSeconds).Distinct().Order();
            Key[] MotionKeys(string target, double fallback, Func<double, double> convert)
            {
                if (!tracks.TryGetValue(target, out var track)) return [];
                var keys = track.Select(point => new Key(AtTick(point.TimeSeconds), convert(point.Value))).ToArray();
                if (PremiereNativeCurves.Write(keys, track.Select(PremiereNativeCurves.Handles.Of).ToArray()) is { } editable)
                    return editable;
                return Approximate(KeyframeAnimation.VisualTargets[target], [track],
                    time => new Key(AtTick(time), convert(ValueAt(target, time, fallback))));
            }

            Key[] PositionKeys(KeyframePoint[] horizontal, KeyframePoint[] vertical)
            {
                var times = KeyTimes(PositionX, PositionY).ToArray();
                var keys = times.Select(PointAt).ToArray();
                var guide = horizontal.Length >= 2 ? horizontal : vertical;
                var consistent = horizontal.Length < 2 || vertical.Length < 2 ||
                    horizontal.Select(point => (point.TimeSeconds, PremiereNativeCurves.Handles.Of(point)))
                        .SequenceEqual(vertical.Select(point => (point.TimeSeconds, PremiereNativeCurves.Handles.Of(point))));
                if (consistent && guide.Length == times.Length &&
                    PremiereNativeCurves.Write(keys, guide.Select(PremiereNativeCurves.Handles.Of).ToArray()) is { } editable)
                    return editable;
                if (!PremiereXmlCurves.HasCurve(horizontal) && !PremiereXmlCurves.HasCurve(vertical))
                    return keys;
                return Approximate("Posición", [horizontal, vertical], PointAt);
            }

            Key PointAt(double time) => new(AtTick(time), .5 + ValueAt(PositionX, time, visual.PositionX),
                .5 + ValueAt(PositionY, time, visual.PositionY));

            Key[] Approximate(string label, KeyframePoint[][] sources, Func<double, Key> at)
            {
                Warnings.Add($"«{clip.Name}» · {label}: se aproximó la curva con claves lineales para Premiere.");
                var samples = PremiereXmlCurves.SampleTimes(sources, montage.Fps, Rational.Zero, clip.Duration, Rational.One, out _);
                return samples.Values.Select(at).ToArray();
            }

            long AtTick(double time) => Ticks(clip.SourceIn + Rational.Time(time) * clip.Speed);
        }

        private XElement VideoComponent(string name, string match, int id, params XElement[] parameters) =>
            Object("VideoFilterComponent", "d10da199-beea-4dd1-b941-ed3a78766d50", 9,
                V("Component", 6, Refs("Params", "Param", parameters), E("Bypass", false), E("DisplayName", name),
                    E("Intrinsic", true), E("ArchivedType", 0), E("ID", id)), E("MatchName", match), E("VideoFilterType", 2));

        private XElement Num(int id, string name, double value, double lower, double upper, IEnumerable<Key> keys,
            bool zoom = false, int controlType = 2) =>
            VideoParam("VideoComponentParam", NumberParamClass, 9, id, name, controlType, new Key(FixedTick, value), keys,
                E("CurrentValue", value), E("LowerBound", lower), E("UpperBound", upper), zoom ? E("UpperUIBound", 200) : null);

        private XElement Point(int id, string name, double x, double y, IEnumerable<Key> keys) =>
            VideoParam("PointComponentParam", PointParamClass, 3, id, name, 6, new Key(FixedTick, x, y), keys);

        private XElement VideoParam(string tag, string classId, int version, int id, string name, int controlType,
            Key initial, IEnumerable<Key> keys, params XElement?[] extra)
        {
            var rows = keys.GroupBy(key => key.Ticks).Select(group => group.Last().Serialize()).ToArray();
            return Object(tag, classId, version, rows.Length == 0 ? E("IsTimeVarying", false) : null,
                E("ParameterControlType", controlType), E("ParameterID", id), E("Name", name), E("StartKeyframe", initial.Serialize()),
                rows.Length == 0 ? null : E("Keyframes", string.Join(';', rows) + ';'), extra);
        }

        private XElement FixedParam(string classId, int id, string name, int controlType, string value, object lower,
            object upper, bool discontinuous = false) => Object("VideoComponentParam", classId, 9,
                E("IsTimeVarying", false), discontinuous ? E("DiscontinuousInterpolate", true) : null,
                E("ParameterControlType", controlType), E("ParameterID", id), E("Name", name),
                E("StartKeyframe", $"{FixedTick},{value},0,0,0,0,0,0"), E("CurrentValue", value),
                E("LowerBound", lower), E("UpperBound", upper));

        private XElement ClipVolume(StreamInfo stream, double gain)
        {
            var level = gain <= -120 ? 0 : Math.Pow(10, gain / 20);
            var layout = AudioLayout(Layout(stream), ChannelType(stream), AudioFrame(stream));
            var stereo = ChannelCount(stream) == 2;
            var name = stereo ? "Stereo" : "Mono";
            var channels = stereo ? "100,101" : "200";
            var config = $$"""{"in":[{"layout":[{{channels}}],"name":"{{name}} In","type":0}],"out":[{"layout":[{{channels}}],"name":"{{name}} Out","type":0}]}""";
            var bypass = Object("AudioComponentParam", "32657501-3aa4-445f-a49b-d09ecb9fa1ae", 9,
                E("ParameterControlType", 4), E("Timestamp", 0), E("Name", "Bypass"));
            var value = Object("AudioComponentParam", "a714635e-a628-4b27-9d59-77eba47dbc1a", 9,
                E("StartKeyframe", new Key(FixedTick, level).Serialize()), E("CurrentValue", level),
                E("ParameterControlType", 2), E("UnitsString", "dB"), E("Timestamp", 0), E("Name", "Level"));
            return Object("AudioFilterComponent", "d77a90a0-6c9e-44bf-9b20-de8c21168fe1", 4,
                V("AudioComponent", 3, V("Component", 6, Refs("Params", "Param", [bypass, value]), E("Bypass", false),
                    E("DisplayName", "Volume"), E("Intrinsic", true), E("ArchivedType", 0), E("ID", 1)),
                    layout, E("AudioComponentType", 0)), E("FilterPreset", 0), E("FilterMatchName", "Internal Volume " + name),
                E("FilterIndex", -1), E("ChannelConfigData", config));
        }
    }
}

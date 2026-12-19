using System.Globalization;
using System.Text;
using System.Xml.Linq;
using Prometheus.Core.Model;
using Prometheus.Core.Primitives;
using Prometheus.Core.Timeline;

namespace Prometheus.Core.Storage;

public sealed record PremiereXmlPackage(XDocument Document, string? Subtitles, IReadOnlyList<string> Warnings);

public static class PremiereXmlExport
{
    internal const long TicksPerSecond = 254016000000;
    private sealed record NestedSequence(string Id, Sequence Montage);
    private sealed record Media(Asset Asset, StreamInfo Stream, string? Path, NestedSequence? Nested = null);
    private sealed record Item(Clip Clip, Media Media, string Id, string Kind, int Track, int Index, int? SourceChannel);

    public static PremiereXmlPackage Create(Project project, string? projectPath, bool includeSubtitles = true, bool keepTransitions = false)
    {
        var sequence = project.ActiveSequence ?? throw new InvalidOperationException("No hay montaje activo.");
        var warnings = new HashSet<string>(StringComparer.Ordinal);
        var assets = project.Assets.ToDictionary(asset => asset.Id);
        var mediaIds = new Dictionary<string, string>(StringComparer.Ordinal);
        var emittedChildren = new HashSet<string>(StringComparer.Ordinal);
        var sequenceNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { sequence.Name };
        var nextClip = 0;
        var nextSequence = 1;
        var body = WriteSequence(sequence, "sequence-1", 0);
        var document = new XDocument(new XDeclaration("1.0", "UTF-8", null),
            new XDocumentType("xmeml", null, null, null), new XElement("xmeml", new XAttribute("version", 4), body));
        return new PremiereXmlPackage(document, includeSubtitles ? SubRip(sequence, assets) : null, warnings.ToArray());

        XElement WriteSequence(Sequence sequence, string id, int depth)
        {
            if (depth >= NestedMediaOperations.MaxDepth)
                throw new InvalidDataException("Demasiados niveles de medios anidados para exportar el XML.");
            var clips = sequence.Clips.ToLookup(clip => clip.TrackId);
            var links = ClipLinkOperations.Normalize(sequence, out var repaired);
            if (repaired) warnings.Add(ClipLinkOperations.ExportWarning(sequence));
            var groupOf = ClipLinkOperations.Index(links);
            var nested = new PremiereNestedExport(sequence, sequenceNames, groupOf);
            var children = new Dictionary<Sequence, NestedSequence>();
            var lanes = new List<(Track Track, XElement Xml, List<Item> Items)>();
            var indexes = new Dictionary<string, int> { ["video"] = 0, ["audio"] = 0 };
            var useSolo = sequence.Tracks.Any(track => track.Kind == "audio" && track.Enabled && track.Solo);

            if (sequence.MasterGainDb != 0)
                warnings.Add("La ganancia maestra requiere revisión en Premiere.");

            foreach (var track in sequence.Tracks.Where(track => track.Role != "subtitle").OrderBy(track => track.Order))
            {
                if (track.Kind is not ("video" or "audio")) continue;
                if (track.Effects.Any(effect => effect.Enabled) || track.GainDb != 0 || track.Balance != 0)
                    warnings.Add("Los efectos y ajustes de mezcla requieren revisión en Premiere.");
                var enabled = track.Enabled && (!useSolo || track.Kind != "audio" || track.Solo);
                var trackClips = clips[track.Id].OrderBy(clip => clip.TimelineStart).ToArray();
                var resolved = trackClips.Select(clip => (Clip: clip, Media: Resolve(clip))).Where(item => item.Media != null).ToArray();
                var paired = track.Kind == "audio";
                for (var side = 0; side < (paired ? 2 : 1); side++)
                {
                    var trackIndex = ++indexes[track.Kind];
                    var lane = new XElement("track");
                    if (paired)
                    {
                        lane.Add(new XAttribute("currentExplodedTrackIndex", side), new XAttribute("totalExplodedTrackCount", 2),
                            new XAttribute("premiereTrackType", "Stereo"), new XElement("outputchannelindex", side + 1));
                    }
                    var items = new List<Item>();
                    foreach (var (clip, candidate) in resolved)
                    {
                        var source = candidate!;
                        var channel = paired ? SourceChannel(clip, source, side) : null;
                        if (paired && channel == null) continue;
                        if (Frames(clip.TimelineStart + clip.Duration, sequence.Fps) <= Frames(clip.TimelineStart, sequence.Fps))
                        {
                            warnings.Add("Se omitieron clips con una duración menor a un fotograma.");
                            continue;
                        }
                        items.Add(new Item(clip, source, "clipitem-" + ++nextClip, track.Kind, trackIndex, items.Count + 1, channel));
                    }
                    lane.Add(new XElement("name", track.Name), Bool("enabled", enabled), Bool("locked", track.Locked));
                    lanes.Add((track, lane, items));
                }
            }

            var available = lanes.SelectMany(lane => lane.Items).Select(item => item.Clip.Id).ToHashSet();
            var editable = sequence.VideoTransitions.Select(transition => keepTransitions
                    ? PremiereTransitions.EditableCut(project, sequence, transition) : null)
                .OfType<PremiereTransitions.Cut>()
                .Where(cut => available.Contains(cut.Left.Id) && available.Contains(cut.Right.Id)).ToArray();
            if (editable.Length != sequence.VideoTransitions.Count || sequence.AudioTransitions.Count > 0)
                warnings.Add($"«{sequence.Name}» incluye transiciones exportadas como cortes.");
            var incoming = editable.ToDictionary(cut => cut.Right.Id);
            var outgoing = editable.ToDictionary(cut => cut.Left.Id);
            foreach (var (_, _, items) in lanes)
            {
                var transitionCount = 0;
                for (var i = 0; i < items.Count; i++)
                {
                    // Premiere resolves numeric link positions across both clips and transitions.
                    items[i] = items[i] with { Index = i + 1 + transitionCount };
                    if (outgoing.ContainsKey(items[i].Clip.Id)) transitionCount++;
                }
            }
            var allItems = lanes.SelectMany(lane => lane.Items).ToLookup(item => item.Clip.Id);
            foreach (var (_, xml, items) in lanes.OrderBy(lane => lane.Track.Kind == "audio"))
            {
                var nodes = new List<XElement>();
                foreach (var item in items)
                {
                    var members = groupOf.TryGetValue(item.Clip.Id, out var group)
                        ? group.ClipIds.SelectMany(id => allItems[id]).ToArray()
                        : allItems[item.Clip.Id].ToArray();
                    var head = incoming.GetValueOrDefault(item.Clip.Id);
                    var tail = outgoing.GetValueOrDefault(item.Clip.Id);
                    nodes.Add(ClipNode(item, members, head?.Lead ?? 0, tail?.Tail ?? 0));
                    if (tail != null) nodes.Add(TransitionNode(tail, sequence.Fps));
                }
                xml.AddFirst(nodes);
            }

            var audio = new XElement("audio",
                new XElement("numOutputChannels", 2),
                new XElement("format", new XElement("samplecharacteristics", new XElement("depth", 16),
                    new XElement("samplerate", sequence.MixSampleRate))),
                new XElement("outputs", Enumerable.Range(1, 2).Select(side => new XElement("group",
                    new XElement("index", side), new XElement("numchannels", 1), new XElement("downmix", 0),
                    new XElement("channel", new XElement("index", side))))),
                lanes.Where(lane => lane.Track.Kind == "audio").Select(lane => lane.Xml));
            var video = new XElement("video", new XElement("format",
                VideoFormat(sequence.Width, sequence.Height, sequence.Fps)),
                lanes.Where(lane => lane.Track.Kind == "video").Select(lane => lane.Xml));
            return new XElement("sequence", new XAttribute("id", id),
                new XAttribute("explodedTracks", "true"), new XElement("name", sequence.Name),
                Rate(sequence.Fps), new XElement("duration", Frames(Rational.Time(sequence.DurationSeconds), sequence.Fps)),
                Timecode(sequence.Fps), new XElement("media", video, audio),
                sequence.Markers.OrderBy(marker => marker.Time).Select(marker => new XElement("marker",
                    new XElement("name", marker.Name), new XElement("in", Frames(marker.Time, sequence.Fps)), new XElement("out", -1))));
            Media? Resolve(Clip clip)
            {
                assets.TryGetValue(clip.AssetId, out var asset);
                var stream = asset?.Streams.FirstOrDefault(stream => stream.Id == clip.StreamId);
                if (clip.NestedContent != null && asset != null && stream != null)
                {
                    var montage = nested.ChildFor(clip);
                    if (!children.TryGetValue(montage, out var child))
                    {
                        child = new("sequence-" + ++nextSequence, montage);
                        children.Add(montage, child);
                    }
                    // Editable children use the canvas on which Prometheus mixes their layers.
                    var geometry = new StreamInfo { Kind = stream.Kind, Duration = stream.Duration,
                        Width = child.Montage.Width, Height = child.Montage.Height, Channels = stream.Channels };
                    return new Media(asset, geometry, null, child);
                }
                var localPath = ResolvePath(asset, projectPath);
                if (stream == null || localPath == null || asset?.TextOverlay != null ||
                    asset?.Source.Kind is "mgt" or "generated")
                {
                    warnings.Add($"«{clip.Name}» requiere un medio renderizado o una ruta local para exportarse.");
                    return null;
                }
                if (!File.Exists(localPath)) warnings.Add($"«{clip.Name}» se exportó con una ruta que requiere reenlace.");
                return new Media(asset!, stream, localPath);
            }

            XElement ClipNode(Item item, Item[] linked, long transitionLead, long transitionTail)
            {
                var (clip, source, id, kind, _, _, channel) = item;
                var rate = sequence.Fps;
                var speed = clip.Speed;
                var extension = new Rational(transitionTail, 1) / rate;
                var extendedIn = clip.SourceIn - new Rational(transitionLead, 1) / rate;
                var sourceOut = clip.SourceIn + clip.Duration * speed + extension;
                var start = Frames(clip.TimelineStart, rate);
                var end = Frames(clip.TimelineStart + clip.Duration, rate);
                var mediaIn = speed == Rational.One ? Frames(extendedIn, rate) : PremiereXmlTimeRemap.RetimedIn(clip.SourceIn, rate, speed);
                var mediaOut = mediaIn + end - start + transitionLead + transitionTail;
                var tickRate = new Rational(TicksPerSecond, 1);
                var sourceInTicks = Frames(extendedIn, tickRate);
                var alignedIn = speed == Rational.One ? extendedIn : new Rational(mediaIn, 1) * speed / rate;
                var alignedInTicks = Frames(alignedIn, tickRate);
                if (sourceInTicks != alignedInTicks)
                    warnings.Add($"«{clip.Name}» ajusta el recorte a la cuadrícula del XML de Premiere para mantener la velocidad y el vínculo de audio.");
                var retimedDuration = Math.Max(Frames(source.Stream.Duration / speed, rate), mediaOut);
                var node = new XElement("clipitem", new XAttribute("id", id));
                if (kind == "audio") node.Add(new XAttribute("premiereChannelType", "stereo"));
                node.Add(new XElement("masterclipid", "master-" + (source.Nested?.Id ?? source.Asset.Id)),
                    new XElement("name", clip.Name), Bool("enabled", clip.Enabled),
                    new XElement("duration", retimedDuration), Rate(rate),
                    new XElement("start", transitionLead == 0 ? start : -1), new XElement("end", transitionTail == 0 ? end : -1),
                    new XElement("in", mediaIn), new XElement("out", mediaOut),
                    new XElement("pproTicksIn", alignedInTicks),
                    new XElement("pproTicksOut", Frames(speed == Rational.One ? sourceOut : alignedIn + clip.Duration * speed, tickRate)),
                    source.Nested is { } child
                        ? emittedChildren.Add(child.Id) ? WriteSequence(child.Montage, child.Id, depth + 1)
                            : new XElement("sequence", new XAttribute("id", child.Id))
                        : FileNode(source, sourceOut));
                if (source.Stream.Kind == "image") node.Add(new XElement("stillframe", "TRUE"));
                if (channel != null) node.Add(new XElement("sourcetrack", new XElement("mediatype", "audio"),
                    new XElement("trackindex", source.Nested != null ? channel - 1 : channel)));
                if (linked.Length > 1)
                    node.Add(linked.Select(other => new XElement("link", new XElement("linkclipref", other.Id),
                        new XElement("mediatype", other.Kind), new XElement("trackindex", other.Track),
                        new XElement("clipindex", other.Index), other.Kind == "audio" ? new XElement("groupindex", 1) : null)));
                if (speed != Rational.One)
                    node.Add(PremiereXmlTimeRemap.Write(speed, sourceInTicks, alignedInTicks, mediaIn, mediaOut, retimedDuration, kind));
                var keyOrigin = speed == Rational.One ? clip.SourceIn : new Rational(mediaIn, 1) / rate;
                node.Add(PremiereXmlAdjustments.Write(clip, sequence, source.Stream, keyOrigin, warnings));
                return node;
            }

            XElement FileNode(Media source, Rational end)
            {
                if (mediaIds.TryGetValue(source.Asset.Id, out var existing)) return new XElement("file", new XAttribute("id", existing));
                var id = "file-" + (mediaIds.Count + 1);
                mediaIds.Add(source.Asset.Id, id);
                var picture = source.Asset.Streams.FirstOrDefault(stream => stream.Kind is "video" or "image");
                var sound = AudioStreams(source.Asset);
                var rate = (picture ?? source.Stream).NominalFps is { N: > 0 } nativeRate ? nativeRate : sequence.Fps;
                var videoMedia = picture == null ? null : new XElement("video", VideoFormat(picture.Width ?? sequence.Width,
                    picture.Height ?? sequence.Height, rate), picture.Kind == "image" ? Bool("stillframe", true) : null);
                var audioMedia = sound.Length == 0 ? null : new XElement("audio",
                    new XElement("samplecharacteristics", new XElement("depth", 16),
                        new XElement("samplerate", sound[0].SampleRate ?? sequence.MixSampleRate)),
                    new XElement("channelcount", sound.Sum(Channels)),
                    sound.Length > 1 ? sound.Select(stream => new XElement("track", new XElement("channelcount", Channels(stream)))) : null);
                return new XElement("file", new XAttribute("id", id), new XElement("name", source.Asset.Name),
                    new XElement("pathurl", FileUrl(source.Path!)), Rate(rate),
                    new XElement("duration", Math.Max(Frames(source.Stream.Duration, rate), Frames(end, rate))),
                    Timecode(rate), new XElement("media", videoMedia, audioMedia));
            }
        }
    }

    private static string FileUrl(string path)
    {
        var uri = new Uri(path).AbsoluteUri;
        if (!OperatingSystem.IsWindows() || !uri.StartsWith("file:///", StringComparison.Ordinal)) return uri;
        var escaped = uri["file:///".Length..];
        return "file://localhost/" + escaped.Replace(":/", "%3a/", StringComparison.Ordinal);
    }

    public static string? ResolvePath(Asset? asset, string? projectPath)
    {
        if (asset == null) return null;
        var locator = asset.EffectiveLocator;
        if (locator?.Path is not { Length: > 0 } path || path.Contains("://", StringComparison.Ordinal)) return null;
        if (locator.Relative && !Path.IsPathFullyQualified(path))
        {
            if (string.IsNullOrEmpty(projectPath)) return null;
            return Path.GetFullPath(path, Path.GetDirectoryName(Path.GetFullPath(projectPath))!);
        }
        return Path.IsPathFullyQualified(path) ? Path.GetFullPath(path) : null;
    }

    private static StreamInfo[] AudioStreams(Asset asset) =>
        asset.Streams.Where(stream => stream.Kind == "audio").OrderBy(stream => stream.Ordinal).ToArray();

    private static int Channels(StreamInfo stream) => Math.Clamp(stream.Channels ?? 2, 1, 64);

    private static int? SourceChannel(Clip clip, Media media, int side)
    {
        var routing = clip.AudioChannelRouting ?? AudioChannelRouting.Original(Channels(media.Stream));
        var channel = side == 0 ? routing.MuteLeft ? null : routing.Left : routing.MuteRight ? null : routing.Right;
        if (channel is not >= 0 || channel >= Channels(media.Stream)) return null;
        if (media.Nested != null) return channel + 1;
        return 1 + channel + AudioStreams(media.Asset).TakeWhile(stream => stream.Id != media.Stream.Id).Sum(Channels);
    }

    internal static long Frames(Rational time, Rational rate)
    {
        if (time.N <= 0) return 0;
        var numerator = (Int128)time.N * rate.N;
        var denominator = (Int128)time.D * rate.D;
        return checked((long)((numerator + denominator / 2) / denominator));
    }

    private static XElement TransitionNode(PremiereTransitions.Cut cut, Rational rate) =>
        new("transitionitem", new XElement("start", cut.Start), new XElement("end", cut.End),
            new XElement("alignment", "center"), new XElement("cutPointTicks", Frames(new Rational(cut.Lead, 1) / rate, new Rational(TicksPerSecond, 1))),
            Rate(rate), new XElement("effect", new XElement("name", PremiereTransitions.DissolveName),
                new XElement("effectid", PremiereTransitions.DissolveName), new XElement("effectcategory", "Dissolve"),
                new XElement("effecttype", "transition"), new XElement("mediatype", "video"),
                new XElement("wipecode", 0), new XElement("wipeaccuracy", 100),
                new XElement("startratio", 0), new XElement("endratio", 1), Bool("reverse", false)));

    private static XElement Bool(string name, bool value) => new(name, value ? "TRUE" : "FALSE");
    private static XElement Rate(Rational rate) => new("rate",
        new XElement("timebase", (int)Math.Round(rate.Seconds)), Bool("ntsc", rate.D == 1001));
    private static XElement Timecode(Rational rate) => new("timecode",
        Rate(rate), new XElement("string", "00:00:00:00"), new XElement("frame", 0), new XElement("displayformat", "NDF"));
    private static XElement VideoFormat(int width, int height, Rational rate) => new("samplecharacteristics",
        Rate(rate), new XElement("width", width), new XElement("height", height),
        Bool("anamorphic", false), new XElement("pixelaspectratio", "square"), new XElement("fielddominance", "none"));

    private static string? SubRip(Sequence sequence, Dictionary<string, Asset> assets)
    {
        if (SubtitleTrack.Find(sequence) is not { Enabled: true } track) return null;
        var result = new StringBuilder();
        var index = 0;
        foreach (var cue in sequence.Clips.Where(clip => clip.Enabled && clip.TrackId == track.Id).OrderBy(clip => clip.TimelineStart))
        {
            var content = assets.GetValueOrDefault(cue.AssetId)?.TextOverlay?.Content;
            if (string.IsNullOrWhiteSpace(content)) continue;
            var clean = string.Join("\r\n", content.ReplaceLineEndings("\n").Split('\n').Where(line => !string.IsNullOrWhiteSpace(line)));
            result.Append(++index).Append("\r\n").Append(Stamp(cue.TimelineStart)).Append(" --> ")
                .Append(Stamp(cue.TimelineStart + cue.Duration)).Append("\r\n").Append(clean).Append("\r\n\r\n");
        }
        return index == 0 ? null : result.ToString();

        static string Stamp(Rational time)
        {
            var ms = Frames(time, new Rational(1000, 1));
            return string.Create(CultureInfo.InvariantCulture, $"{ms / 3600000:00}:{ms / 60000 % 60:00}:{ms / 1000 % 60:00},{ms % 1000:000}");
        }
    }
}

using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Prometheus.Core.Model;
using Prometheus.Core.Primitives;
using Prometheus.Core.Timeline;

namespace Prometheus.Core.Storage;

/// <summary>Read-only importer for the Premiere 24 native project graph.</summary>
public sealed class PremiereProjectDocument
{
    private readonly string _path;
    private readonly XElement _data;
    private readonly XElement[] _sequences;
    private readonly Dictionary<string, XElement> _objects;
    private readonly Dictionary<string, XElement> _uniqueObjects;

    private PremiereProjectDocument(string path, XElement data)
    {
        _path = path;
        _data = data;
        _sequences = data.Elements("Sequence").Where(sequence => sequence.Element("TrackGroups") != null).ToArray();
        if (_sequences.Length == 0) throw new InvalidDataException("El proyecto de Premiere no contiene un montaje importable.");
        _objects = Index(data, "ObjectID");
        _uniqueObjects = Index(data, "ObjectUID");
    }

    public IReadOnlyList<string> SequenceNames => _sequences.Select(SequenceName).ToArray();

    public IReadOnlyList<PremiereSequenceChoice> ImportChoices =>
        PremiereNestedImport.Describe(_sequences, SequenceName, sequence =>
            TrackGroups(sequence).SelectMany(group => Walk(group.Element("TrackGroup"), "Tracks", "Track"))
                .Select(track => Resolve(track)?.Element("ClipTrack"))
                .SelectMany(track => Walk(track?.Element("ClipItems"), "TrackItems", "TrackItem"))
                .Select(item => ChildSequence(ClipSource(Resolve(item)))).OfType<XElement>());

    private static string SequenceName(XElement node) => Name(node, "Montaje importado");

    private IEnumerable<XElement> TrackGroups(XElement sequence) =>
        Walk(sequence, "TrackGroups", "TrackGroup").Select(group => Resolve(group.Element("Second"))).OfType<XElement>();

    private XElement? ChildSequence(XElement? source)
    {
        var node = Resolve(source?.Element("SequenceSource")?.Element("Sequence"));
        return node?.Name == "Sequence" && node.Element("TrackGroups") != null ? node : null;
    }

    private XElement? ClipSource(XElement? item)
    {
        var subclip = Resolve(item?.Element("ClipTrackItem")?.Element("SubClip"));
        return Resolve(Resolve(subclip?.Element("Clip"))?.Element("Clip")?.Element("Source"));
    }

    public static PremiereProjectDocument Read(string file)
    {
        var path = Path.GetFullPath(file);
        using var stream = File.OpenRead(path);
        var gzip = stream.ReadByte() == 0x1f && stream.ReadByte() == 0x8b;
        stream.Position = 0;
        using var decompressor = gzip ? new GZipStream(stream, CompressionMode.Decompress, leaveOpen: true) : null;
        using var reader = XmlReader.Create((Stream?)decompressor ?? stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = 128 * 1024 * 1024
        });
        var data = XDocument.Load(reader).Root;
        if (data?.Name != "PremiereData" || data.Element("Project") == null)
            throw new InvalidDataException("Selecciona un proyecto .prproj de Premiere Pro.");
        return new PremiereProjectDocument(path, data);
    }

    public PremiereXmlImport ConvertSequence(int index) => ConvertSequences([index]);

    public PremiereXmlImport ConvertSequences(IReadOnlyList<int> indexes)
    {
        var assets = new Dictionary<string, Asset>(StringComparer.Ordinal);
        var nested = new PremiereNestedImport((reader, source, project, sequence, warnings) =>
            ReadSequence(source, project, sequence, assets, warnings, reader), SequenceName);
        return PremiereSequenceImport.Convert(Path.GetFileNameWithoutExtension(_path), SequenceNames, indexes,
            (index, project, sequence, warnings) => nested.Read(_sequences[index], project, sequence, warnings));
    }

    private void ReadSequence(XElement root, Project project, Sequence sequence, Dictionary<string, Asset> assets,
        HashSet<string> warnings, PremiereNestedImport nested)
    {
        var references = new Dictionary<Clip, XElement>();
        var transitions = new List<(Track Lane, XElement Source)>();
        var groups = TrackGroups(root).ToArray();
        var videoGroup = groups.FirstOrDefault(group => group.Name == "VideoTrackGroup");
        var audioGroup = groups.FirstOrDefault(group => group.Name == "AudioTrackGroup");
        if (videoGroup == null && audioGroup == null)
            throw new InvalidDataException("El montaje no declara pistas de Premiere reconocibles.");
        if (videoGroup != null)
        {
            sequence.Fps = Rate(videoGroup.Element("TrackGroup")) ??
                throw new InvalidDataException("El montaje no declara una tasa de fotogramas válida.");
            if (Dimensions(videoGroup) is { } size)
                (sequence.Width, sequence.Height) = size;
        }
        if (Rate(audioGroup?.Element("TrackGroup")) is { } sampleRate && sampleRate.D == 1 && sampleRate.N is >= 8000 and <= 192000)
            sequence.MixSampleRate = (int)sampleRate.N;

        var clips = new Dictionary<string, Clip>(StringComparer.Ordinal);
        if ((string?)_data.Elements("Project").FirstOrDefault(project => project.Attribute("ObjectID") != null)
                ?.Attribute("Version") is { } version && version != "42")
            warnings.Add("El proyecto usa una revisión distinta de la verificada en Premiere 24.6.1.");
        foreach (var (group, kind) in new[] { (videoGroup, "video"), (audioGroup, "audio") })
        {
            var position = 0;
            foreach (var reference in Walk(group?.Element("TrackGroup"), "Tracks", "Track"))
            {
                var sourceTrack = Resolve(reference)?.Element("ClipTrack");
                if (sourceTrack == null)
                {
                    warnings.Add("Se omitió una pista con una referencia ausente.");
                    continue;
                }
                var metadata = sourceTrack.Element("Track");
                var lane = new Track { Kind = kind, Order = position++,
                    Name = metadata?.Element("Node")?.Element("Properties")?.Element("MZ.TrackName")?.Value
                        ?? Name(metadata, (kind == "video" ? "V" : "A") + position),
                    Enabled = !True(metadata?.Element("IsMuted")), Locked = True(metadata?.Element("IsLocked")) };
                sequence.Tracks.Add(lane);
                foreach (var clipRef in Walk(sourceTrack.Element("ClipItems"), "TrackItems", "TrackItem"))
                {
                    var item = Resolve(clipRef);
                    var id = (string?)item?.Attribute("ObjectID");
                    if (id == null || clips.ContainsKey(id) || ReadClip(item!, lane, project, sequence, assets, warnings, references) is not { } clip)
                    {
                        warnings.Add("Se omitió un clip sin posición o sin referencia válida.");
                        continue;
                    }
                    clips.Add(id, clip);
                    sequence.Clips.Add(clip);
                }
                foreach (var transitionRef in Walk(sourceTrack.Element("TransitionItems"), "TrackItems", "TrackItem"))
                {
                    if (Resolve(transitionRef) is { } transition) transitions.Add((lane, transition));
                    else warnings.Add("Una transición sin referencia válida se importó como corte.");
                }
            }
        }

        if (sequence.Tracks.All(track => track.Kind != "video")) sequence.Tracks.Add(new Track { Name = "V1" });
        if (sequence.Tracks.All(track => track.Kind != "audio")) sequence.Tracks.Add(new Track { Kind = "audio", Name = "A1" });
        RestoreLinks(sequence, root, clips, warnings);
        nested.Attach(project, sequence, references, warnings);
        foreach (var (lane, source) in transitions) RestoreTransition(project, sequence, lane, source, warnings);
        RestoreMarkers(sequence, root, warnings);
    }

    private Clip? ReadClip(XElement item, Track track, Project project, Sequence sequence, Dictionary<string, Asset> assets,
        HashSet<string> warnings, Dictionary<Clip, XElement> references)
    {
        var clipItem = item.Element("ClipTrackItem");
        var placement = clipItem?.Element("TrackItem");
        var start = Number(placement, "Start") ?? 0;
        var end = Number(placement, "End");
        if (placement == null || start < 0 || end == null || end <= start) return null;
        var subclip = Resolve(clipItem?.Element("SubClip"));
        var name = Name(subclip, "Medio de Premiere");
        var sourceClip = Resolve(subclip?.Element("Clip"));
        var timing = sourceClip?.Element("Clip");
        var source = Resolve(timing?.Element("Source"));
        var sourceTime = Math.Max(0, Number(timing, "InPoint") ?? 0);
        var backwards = True(timing?.Element("PlayBackwards"));
        if (backwards && Number(source, "OriginalDuration") is > 0 and var sourceLength &&
            Number(timing, "OutPoint") is >= 0 and var backwardsOut && backwardsOut <= sourceLength)
            sourceTime = sourceLength - backwardsOut;
        var duration = end.Value - start;
        var effects = Resolve(clipItem?.Element("ComponentOwner")?.Element("Components"));
        var speed = ReadSpeed(timing, effects, name, backwards, sourceTime, duration, sequence.Fps, warnings);
        var fitted = Number(sourceClip, "ScaleToFramePolicy") == 1;

        var clip = new Clip { Name = name, TrackId = track.Id, TimelineStart = Time(start), Duration = Time(duration),
            SourceIn = Time(sourceTime), Speed = speed, Enabled = !True(clipItem?.Element("IsMuted")) &&
                !False(placement.Element("IsEnabled")) && !True(placement.Element("IsDisabled")) };
        if (ChildSequence(source) is { } child)
        {
            references.Add(clip, child);
            var size = Dimensions(TrackGroups(child).FirstOrDefault(group => group.Name == "VideoTrackGroup")) ??
                (sequence.Width, sequence.Height);
            PremiereNativeAdjustments.Read(clip, sequence, new StreamInfo { Kind = track.Kind, Width = size.Width, Height = size.Height },
                fitted, effects, Resolve, warnings);
            return clip;
        }

        var media = Resolve(source?.Element("MediaSource")?.Element("Media"));
        var path = MediaPath(media);
        if (path == null)
        {
            warnings.Add($"«{name}» requiere enlazar un medio. Los anidados y generadores propietarios necesitan un render.");
            var leaf = new string(name.Select(c => c is '/' or '\\' || Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray());
            path = Path.Combine(Path.GetDirectoryName(_path)!, ".origen-premiere", Guid.NewGuid().ToString("N"), "Medio " + leaf);
        }

        var mediaId = (string?)media?.Attribute("ObjectUID") ?? path;
        if (!assets.TryGetValue(mediaId, out var asset))
        {
            asset = new Asset { Id = Guid.NewGuid().ToString("N"), Name = media?.Element("Title")?.Value ?? name,
                Source = new MediaSource { Uri = path }, Representations = [new MediaRepresentation { Locator = new Locator(path) }] };
            assets.Add(mediaId, asset);
            project.Assets.Add(asset);
        }

        var kind = track.Kind;
        if (kind == "video" && Path.GetExtension(path).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".webp" or ".bmp")
            kind = "image";
        var stream = asset.Streams.Find(stream => stream.Kind == kind);
        if (stream == null)
        {
            var native = Resolve(media?.Element(kind == "audio" ? "AudioStream" : "VideoStream"));
            var size = Dimensions(native) ?? Dimensions(item) ?? (sequence.Width, sequence.Height);
            var sampleRate = Rate(native);
            stream = new StreamInfo { Id = Guid.NewGuid().ToString("N"), Kind = kind,
                Ordinal = kind == "audio" && media?.Element("VideoStream") != null ? 1 : 0,
                NominalFps = kind == "audio" ? sequence.Fps : sampleRate ?? sequence.Fps,
                Width = kind == "audio" ? null : size.Width, Height = kind == "audio" ? null : size.Height,
                Channels = kind == "audio" ? ChannelCount(native) : null,
                SampleRate = kind == "audio" && sampleRate is { D: 1, N: > 0 and <= 192000 } hz ? (int)hz.N : null,
                Duration = Time(Math.Max(0, Number(native, "Duration") ?? Number(source, "OriginalDuration") ?? 0)) };
            asset.Streams.Add(stream);
        }
        var sourceEnd = Time(sourceTime) + Time(duration) * speed;
        if (stream.Duration < sourceEnd) stream.Duration = sourceEnd;
        clip.AssetId = asset.Id;
        clip.StreamId = stream.Id;
        clip.AudioChannelRouting = kind == "audio" ? Routing(sourceClip, source, stream.Channels, warnings) : null;
        PremiereNativeAdjustments.Read(clip, sequence, stream, fitted, effects, Resolve, warnings);
        return clip;
    }

    private Rational ReadSpeed(XElement? timing, XElement? effects, string name, bool backwards, long sourceIn, long duration,
        Rational fps, HashSet<string> warnings)
    {
        var remapped = Walk(effects?.Element("ComponentChain"), "Components", "Component").Select(Resolve)
            .Any(effect => effect?.Element("MatchName")?.Value.Contains("Time Remap", StringComparison.OrdinalIgnoreCase) == true &&
                !True(effect.Element("Component")?.Element("Bypass")));
        var raw = timing?.Element("PlaybackSpeed")?.Value;
        var rate = 1m;
        if (remapped || backwards || raw != null &&
            (!decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out rate) || rate is < .000001m or > 1000m))
        {
            warnings.Add($"«{name}» usa reproducción inversa o un remapeo de velocidad que requiere revisión. Se importó a velocidad normal.");
            return Rational.One;
        }
        var speed = new Rational((long)Math.Round(rate * 1000000), 1000000);
        if (Number(timing, "OutPoint") is { } sourceOut && sourceOut > sourceIn && fps.N > 0 &&
            Math.Abs((sourceOut - sourceIn) / (double)PremiereXmlExport.TicksPerSecond - Time(duration).Seconds * speed.Seconds) >
                Math.Max(1, speed.Seconds) / fps.Seconds)
            warnings.Add($"«{name}» usa un rango de origen que requiere revisión para la velocidad importada.");
        return speed;
    }

    private AudioChannelRouting? Routing(XElement? sourceClip, XElement? source, int? channelCount, HashSet<string> warnings)
    {
        var parts = Walk(sourceClip, "SecondaryContents", "SecondaryContentItem").Select(Resolve).OfType<XElement>().ToArray();
        if (parts.Length == 0) return null;
        if (parts.Any(part => Resolve(part.Element("Content")) != source) || parts.Length > 2)
        {
            warnings.Add("Algunas asignaciones de audio avanzadas requieren revisión en Controles de medio → Audio.");
            return null;
        }
        int? Get(XElement part) => Number(part, "ChannelIndex") is >= 0 and <= 63 and var index &&
            (channelCount == null || index < channelCount) ? (int)index : null;
        var left = Get(parts[0]);
        var right = parts.Length == 1 ? left : Get(parts[1]);
        if (left == null || right == null) warnings.Add("Algunos canales de audio requieren una nueva asignación.");
        return new AudioChannelRouting(left, right);
    }

    private static void RestoreTransition(Project project, Sequence sequence, Track lane, XElement native, HashSet<string> warnings)
    {
        var data = native.Element("TransitionTrackItem");
        var item = data?.Element("TrackItem");
        var name = data?.Element("MatchName")?.Value ?? data?.Element("DisplayName")?.Value ?? "Transición";
        var start = Number(item, "Start") ?? 0;
        var end = Number(item, "End") ?? 0;
        var outgoing = True(data?.Element("HasOutgoingClip"));
        var incoming = True(data?.Element("HasIncomingClip"));
        if (start < 0 || end <= start || (!outgoing && !incoming))
        {
            warnings.Add($"«{name}» se importó como corte por su intervalo.");
            return;
        }

        var clips = sequence.Clips.Where(clip => clip.TrackId == lane.Id).ToArray();
        var begin = Time(start);
        var finish = Time(end);
        var preferred = Time(start + Math.Clamp(Number(data, "Alignment") ?? (end - start) / 2, 0, end - start));
        var ends = clips.ToLookup(clip => clip.TimelineStart + clip.Duration);
        var starts = clips.ToLookup(clip => clip.TimelineStart);
        var cuts = (incoming ? starts.Select(group => group.Key) : ends.Select(group => group.Key))
            .Where(cut => cut >= begin && cut <= finish && (!outgoing || ends[cut].Count() == 1) &&
                (!incoming || starts[cut].Count() == 1)).ToArray();
        var pivot = cuts.Contains(preferred) ? preferred : cuts.Length == 1 ? cuts[0] : default;
        var left = outgoing ? ends[pivot].FirstOrDefault() : null;
        var right = incoming ? starts[pivot].FirstOrDefault() : null;
        if (pivot.D == 0)
        {
            warnings.Add($"«{name}» se importó como corte porque sus cápsulas necesitan revisión.");
            return;
        }

        if (lane.Kind == "video" && left != null && right != null)
        {
            var kind = name switch
            {
                "AE.ADBE Cross Dissolve New" or "AE.ADBE Cross Dissolve" or "Cross Dissolve" => VideoTransitionOperations.Dissolve,
                "AE.ADBE Dip To Black" or "Dip to Black" => VideoTransitionOperations.DipBlack,
                "AE.ADBE Dip To White" or "Dip to White" => VideoTransitionOperations.DipWhite,
                _ => null
            };
            if (kind != null)
            {
                var frames = (int)Math.Min(int.MaxValue, PremiereXmlExport.Frames(finish - begin, sequence.Fps));
                var available = VideoTransitionOperations.MaximumFrames(project, sequence, left.Id, right.Id, kind);
                var repeat = kind == VideoTransitionOperations.Dissolve && available < frames;
                if (repeat) available = VideoTransitionOperations.MaximumFrames(project, sequence, left.Id, right.Id, kind, repeatEdgeFrames: true);
                var count = Math.Min(frames, available);
                if (count >= VideoTransitionOperations.MinimumFrames(kind))
                {
                    sequence.VideoTransitions.Add(new VideoTransition { LeftClipId = left.Id, RightClipId = right.Id,
                        Kind = kind, DurationFrames = count, RepeatEdgeFrames = repeat });
                    if (count != frames || (pivot - begin) * sequence.Fps != new Rational(count / 2 + count % 2, 1) || repeat)
                        warnings.Add($"«{name}» se ajustó al corte y a los fotogramas disponibles en Prometheus.");
                    return;
                }
            }
        }
        if (lane.Kind == "audio" && name is ("Constant Gain" or "Constant Power" or "Exponential Fade"))
        {
            var kind = outgoing && incoming ? AudioTransitionOperations.Crossfade :
                incoming ? AudioTransitionOperations.FadeIn : AudioTransitionOperations.FadeOut;
            var anchor = (left ?? right)!;
            var successor = kind == AudioTransitionOperations.Crossfade ? right?.Id : null;
            var seconds = (finish - begin).Seconds;
            var available = AudioTransitionOperations.MaximumSeconds(project, sequence, kind, anchor.Id, successor);
            if (available >= 1d / 48000)
            {
                sequence.AudioTransitions.Add(new AudioTransition { ClipId = anchor.Id, RightClipId = successor,
                    Kind = kind, DurationSeconds = Math.Min(seconds, available) });
                if (name != "Constant Gain" || available < seconds ||
                    outgoing && incoming && pivot - begin != finish - pivot)
                    warnings.Add($"«{name}» se adaptó a la curva o al intervalo de Prometheus.");
                return;
            }
        }
        warnings.Add($"«{name}» se importó como corte.");
    }

    private void RestoreLinks(Sequence sequence, XElement root, Dictionary<string, Clip> clips, HashSet<string> warnings)
    {
        var membership = new Dictionary<string, LinkGroup>(StringComparer.Ordinal);
        foreach (var linkRef in root.Descendants("Link").Where(link => link.Attribute("ObjectRef") != null))
        {
            var link = Resolve(linkRef)?.Element("TrackItemGroup");
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var reference in Walk(link, "TrackItems", "TrackItem"))
            {
                if ((string?)reference.Attribute("ObjectRef") is { } id && clips.TryGetValue(id, out var clip)) ids.Add(clip.Id);
                else warnings.Add("Algunos vínculos apuntan a clips ausentes.");
            }
            if (ids.Count < 2) continue;
            foreach (var overlapping in ids.Select(id => membership.GetValueOrDefault(id)).OfType<LinkGroup>().Distinct().ToArray())
            {
                ids.UnionWith(overlapping.ClipIds);
                sequence.LinkGroups.Remove(overlapping);
            }
            var group = new LinkGroup { ClipIds = ids.ToList() };
            sequence.LinkGroups.Add(group);
            foreach (var id in ids) membership[id] = group;
        }
    }

    private void RestoreMarkers(Sequence sequence, XElement root, HashSet<string> warnings)
    {
        var collection = Resolve(root.Element("MarkerOwner")?.Element("Markers"));
        foreach (var entry in Walk(collection, "Markers", "Marker"))
        {
            var data = Resolve(entry.Element("Second"));
            if (data?.Element("DVAMarker")?.Value is not { } json) continue;
            try
            {
                using var parsed = JsonDocument.Parse(json);
                if (parsed.RootElement.TryGetProperty("DVAMarker", out var marker) &&
                    marker.TryGetProperty("mStartTime", out var time) &&
                    time.TryGetProperty("ticks", out var ticks) &&
                    ticks.TryGetInt64(out var value) && value >= 0)
                {
                    var name = marker.TryGetProperty("mName", out var label) && label.ValueKind == JsonValueKind.String
                        ? label.GetString() : null;
                    sequence.Markers.Add(new SequenceMarker { Name = name ?? "Marcador", Time = Time(value) });
                }
            }
            catch (Exception exception) when (exception is JsonException or InvalidOperationException)
            { warnings.Add("Se omitió un marcador de secuencia que no se pudo leer."); }
        }
    }

    private string? MediaPath(XElement? media)
    {
        var directory = Path.GetDirectoryName(_path)!;
        string? expected = null;
        foreach (var node in new[] { "ActualMediaFilePath", "FilePath", "RelativePath" })
        {
            var raw = media?.Element(node)?.Value.Trim();
            if (string.IsNullOrEmpty(raw) || raw.StartsWith(@"\\", StringComparison.Ordinal) ||
                raw.StartsWith("//", StringComparison.Ordinal) || raw.Contains("://", StringComparison.Ordinal)) continue;
            if (node != "RelativePath" && !Path.IsPathFullyQualified(raw)) continue;
            try
            {
                var path = Path.GetFullPath(raw, directory);
                if (File.Exists(path)) return path;
                expected ??= path;
            }
            catch (Exception exception) when (exception is IOException or ArgumentException or NotSupportedException) { }
        }
        return expected;
    }

    private XElement? Resolve(XElement? reference)
    {
        if ((string?)reference?.Attribute("ObjectRef") is { } id) return _objects.GetValueOrDefault(id);
        if ((string?)reference?.Attribute("ObjectURef") is { } unique) return _uniqueObjects.GetValueOrDefault(unique);
        return reference?.HasElements == true ? reference : null;
    }

    private static Dictionary<string, XElement> Index(XElement data, string attribute)
    {
        var result = new Dictionary<string, XElement>(StringComparer.Ordinal);
        foreach (var node in data.Elements())
            if ((string?)node.Attribute(attribute) is { Length: > 0 } id) result.TryAdd(id, node);
        return result;
    }

    private static IEnumerable<XElement> Walk(XElement? parent, string container, string item) =>
        (parent?.Element(container)?.Elements(item) ?? []).OrderBy(element => int.TryParse((string?)element.Attribute("Index"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var index) ? index : 0);

    private static (int Width, int Height)? Dimensions(XElement? node)
    {
        var pieces = node?.Element("FrameRect")?.Value.Split(',');
        if (pieces is not { Length: 4 } || !int.TryParse(pieces[0], out var left) || !int.TryParse(pieces[1], out var top) ||
            !int.TryParse(pieces[2], out var right) || !int.TryParse(pieces[3], out var bottom) ||
            right <= left || bottom <= top || (long)right - left > 16384 || (long)bottom - top > 16384) return null;
        return (right - left, bottom - top);
    }

    private static int? ChannelCount(XElement? node)
    {
        if (node?.Element("AudioChannelLayout")?.Value is not { } raw) return null;
        try
        {
            using var json = JsonDocument.Parse(raw);
            return json.RootElement.ValueKind == JsonValueKind.Array ? json.RootElement.GetArrayLength() : null;
        }
        catch (JsonException) { return null; }
    }

    private static string Name(XElement? node, string fallback) =>
        node?.Element("Name")?.Value.Trim() is { Length: > 0 } name ? name : fallback;
    private static bool True(XElement? node) => string.Equals(node?.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase);
    private static bool False(XElement? node) => string.Equals(node?.Value.Trim(), "false", StringComparison.OrdinalIgnoreCase);
    private static long? Number(XElement? node, string name) =>
        long.TryParse(node?.Element(name)?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;
    private static Rational? Rate(XElement? node) => Number(node, "FrameRate") is > 0 and var ticks
        ? new Rational(PremiereXmlExport.TicksPerSecond, ticks) : null;
    private static Rational Time(long ticks) => new(ticks, PremiereXmlExport.TicksPerSecond);
}

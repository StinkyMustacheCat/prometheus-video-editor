using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using Prometheus.Core.Model;
using Prometheus.Core.Primitives;
using Prometheus.Core.Timeline;

namespace Prometheus.Core.Storage;

public sealed record PremiereXmlImport(Project Project, IReadOnlyList<string> Warnings);

/// <summary>Reads the Final Cut Pro XML interchange format exported by Premiere.</summary>
public sealed class PremiereXmlDocument
{
    private const long PremiereTicksPerSecond = 254016000000;
    private const string DefaultSequenceName = "Montaje importado";
    private readonly string _directory;
    private readonly string _name;
    private readonly XElement[] _sequences;
    private readonly Dictionary<string, XElement> _files;
    private readonly Dictionary<string, XElement> _definitions;
    private sealed record ImportedClip(Clip Clip, XElement Node, string Kind, int Track, int Index);

    private PremiereXmlDocument(string path, XElement root)
    {
        _directory = Path.GetDirectoryName(path)!;
        _name = Path.GetFileNameWithoutExtension(path);
        var definitions = root.Descendants("sequence").Where(sequence => sequence.Element("media") != null).ToArray();
        var topLevel = definitions.Where(sequence =>
            !sequence.Ancestors().Any(ancestor => ancestor.Name.LocalName is "clipitem" or "clip" or "sequence")).ToArray();
        _definitions = topLevel.Concat(definitions).Where(sequence => sequence.Attribute("id") != null)
            .GroupBy(sequence => sequence.Attribute("id")!.Value, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var sequences = topLevel.Where(sequence =>
            (string?)sequence.Attribute("id") is not { } id || _definitions[id] == sequence).ToList();
        var seen = sequences.ToHashSet();
        for (var i = 0; i < sequences.Count; i++)
            foreach (var child in ChildSequences(sequences[i]))
                if (seen.Add(child)) sequences.Add(child);
        _sequences = sequences.ToArray();
        if (_sequences.Length == 0)
            throw new InvalidDataException("El XML no contiene montajes de Premiere que se puedan importar.");
        _files = root.Descendants("file").Where(file => file.Attribute("id") != null)
            .GroupBy(file => file.Attribute("id")!.Value, StringComparer.Ordinal)
            .ToDictionary(group => group.Key,
                group => group.OrderByDescending(file => file.Element("pathurl") != null)
                    .ThenByDescending(file => file.HasElements).First(), StringComparer.Ordinal);
    }

    public IReadOnlyList<string> SequenceNames => _sequences.Select(SequenceName).ToArray();

    public IReadOnlyList<PremiereSequenceChoice> ImportChoices =>
        PremiereNestedImport.Describe(_sequences, SequenceName, ChildSequences);

    private IEnumerable<XElement> ChildSequences(XElement sequence) =>
        (sequence.Element("media")?.Elements().Elements("track")
            .Elements().Where(node => node.Name.LocalName is "clipitem" or "generatoritem") ?? [])
            .Select(clip => ChildSequence(clip.Element("sequence"))).OfType<XElement>();

    private static string SequenceName(XElement node) => Name(node, DefaultSequenceName);

    private XElement? ChildSequence(XElement? reference)
    {
        if ((string?)reference?.Attribute("id") is { } id && _definitions.TryGetValue(id, out var definition)) return definition;
        return reference?.Element("media") != null ? reference : null;
    }

    public static PremiereXmlDocument Read(string path)
    {
        var full = Path.GetFullPath(path);
        using var reader = XmlReader.Create(full, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Ignore,
            XmlResolver = null,
            MaxCharactersInDocument = 64 * 1024 * 1024
        });
        var root = XDocument.Load(reader).Root;
        if (root == null || root.Name != "xmeml" || (string?)root.Attribute("version") is not ("4" or "5"))
            throw new InvalidDataException("Selecciona un XML de intercambio de Premiere (xmeml, versión 4 o 5).");
        return new(full, root);
    }

    public PremiereXmlImport ConvertSequence(int index) => ConvertSequences([index]);

    public PremiereXmlImport ConvertSequences(IReadOnlyList<int> indexes)
    {
        var assets = new Dictionary<string, Asset>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var nested = new PremiereNestedImport((reader, source, project, sequence, warnings) =>
            ReadSequence(source, project, sequence, assets, warnings, reader), SequenceName);
        return PremiereSequenceImport.Convert(_name, SequenceNames, indexes,
            (index, project, sequence, warnings) => nested.Read(_sequences[index], project, sequence, warnings));
    }

    private void ReadSequence(XElement source, Project project, Sequence target, Dictionary<string, Asset> assets,
        HashSet<string> warnings, PremiereNestedImport nested)
    {
        target.Fps = ReadRate(source) ?? throw new InvalidDataException("El montaje no declara una tasa de fotogramas válida.");
        var media = source.Element("media")!;
        var format = media.Element("video")?.Element("format")?.Element("samplecharacteristics");
        target.Width = PositiveInt(format, "width") ?? target.Width;
        target.Height = PositiveInt(format, "height") ?? target.Height;
        target.MixSampleRate = PositiveInt(media.Element("audio")?.Element("format")?.Element("samplecharacteristics"),
            "samplerate") ?? target.MixSampleRate;
        var fromPremiere = source.Attribute("MZ.Sequence.EditingModeGUID") != null;
        var clips = new List<ImportedClip>();
        var references = new Dictionary<Clip, XElement>();
        var transitions = new List<(Track Track, XElement Node)>();
        foreach (var kind in new[] { "video", "audio" })
        {
            var tracks = media.Element(kind)?.Elements("track").ToArray() ?? [];
            for (var position = 0; position < tracks.Length; position++)
            {
                var trackNode = tracks[position];
                var track = new Track
                {
                    Kind = kind, Order = position,
                    Name = Name(trackNode, (kind == "video" ? "V" : "A") + (position + 1)),
                    Locked = IsTrue(trackNode.Element("locked")),
                    Enabled = !IsFalse(trackNode.Element("enabled"))
                };
                target.Tracks.Add(track);
                var entries = trackNode.Elements().Where(e => e.Name.LocalName is "clipitem" or "transitionitem" or "generatoritem").ToArray();
                for (var i = 0; i < entries.Length; i++)
                {
                    var entry = entries[i];
                    if (entry.Name == "transitionitem")
                    {
                        transitions.Add((track, entry));
                        continue;
                    }
                    var previous = i > 0 && entries[i - 1].Name == "transitionitem" ? entries[i - 1] : null;
                    var next = i + 1 < entries.Length && entries[i + 1].Name == "transitionitem" ? entries[i + 1] : null;
                    var clip = ReadClip(entry, track, trackNode, target, previous, next, project, assets, warnings, fromPremiere, references);
                    if (clip == null) continue;
                    target.Clips.Add(clip);
                    clips.Add(new(clip, entry, kind, position + 1, i + 1));
                }
            }
        }
        if (target.Tracks.All(track => track.Kind != "video")) target.Tracks.Add(new Track { Kind = "video", Name = "V1" });
        if (target.Tracks.All(track => track.Kind != "audio")) target.Tracks.Add(new Track { Kind = "audio", Name = "A1" });
        RestoreLinks(target, clips, warnings);
        ConsolidateStereoTracks(target, media.Element("audio"), references);
        nested.Attach(project, target, references, warnings);
        foreach (var (track, transition) in transitions)
            ReadTransition(project, target, track, transition, warnings);
        foreach (var marker in source.Elements("marker").Concat(source.Element("markers")?.Elements("marker") ?? []))
        {
            if (Number(marker, "in") is not >= 0) continue;
            target.Markers.Add(new SequenceMarker
            {
                Name = Name(marker, "Marcador"), Time = AtFrame(Number(marker, "in")!.Value, target.Fps)
            });
        }
    }

    private static void ReadTransition(Project project, Sequence sequence, Track track, XElement node, HashSet<string> warnings)
    {
        var effect = node.Element("effect");
        var name = effect?.Element("effectid")?.Value;
        if (track.Kind == "video" && name is (PremiereTransitions.DissolveName or PremiereTransitions.DissolveMatch) &&
            Number(node, "start") is { } start && Number(node, "end") is { } end &&
            end - start is >= 2 and <= int.MaxValue && CutAt(node, sequence.Fps) is { } pivot)
        {
            var cut = AtFrame(pivot, sequence.Fps);
            var lane = sequence.Clips.Where(clip => clip.TrackId == track.Id).ToArray();
            var left = lane.FirstOrDefault(clip => clip.TimelineStart + clip.Duration == cut);
            var right = lane.FirstOrDefault(clip => clip.TimelineStart == cut);
            var frames = (int)(end - start);
            if (left != null && right != null &&
                VideoTransitionOperations.MaximumFrames(project, sequence, left.Id, right.Id, VideoTransitionOperations.Dissolve) >= frames)
            {
                sequence.VideoTransitions.Add(new VideoTransition { Kind = VideoTransitionOperations.Dissolve,
                    LeftClipId = left.Id, RightClipId = right.Id, DurationFrames = frames });
                if (pivot - start != frames / 2 + frames % 2)
                    warnings.Add("Se centró una disolvencia de Premiere en el corte.");
                return;
            }
        }
        warnings.Add("Las transiciones se importaron como cortes.");
    }

    private Clip? ReadClip(XElement entry, Track track, XElement trackNode, Sequence sequence, XElement? previous, XElement? next,
        Project project, Dictionary<string, Asset> assets, HashSet<string> warnings, bool fromPremiere,
        Dictionary<Clip, XElement> references)
    {
        var sequenceRate = sequence.Fps;
        var name = Name(entry, "Medio de Premiere");
        var start = Number(entry, "start");
        var end = Number(entry, "end");
        var headAdvance = 0L;
        if (start == -1)
        {
            start = CutAt(previous, sequenceRate);
            if (start != null && Number(previous, "start") is { } head)
                headAdvance = Math.Max(0, start.Value - head);
        }
        if (end == -1) end = CutAt(next, sequenceRate);
        if (start is not >= 0 || end == null || end <= start)
        {
            warnings.Add($"«{name}» quedó fuera porque su posición en el montaje no es válida.");
            return null;
        }

        var file = entry.Element("file");
        var fileId = (string?)file?.Attribute("id");
        if (fileId != null && _files.TryGetValue(fileId, out var declared) && file?.Element("pathurl") == null)
            file = declared;
        var child = ChildSequence(entry.Element("sequence"));
        var sourceRate = ReadRate(entry) ?? ReadRate(file) ?? ReadRate(child) ?? sequenceRate;
        var duration = AtFrame(end.Value - start.Value, sequenceRate);
        var speed = PremiereXmlTimeRemap.Read(entry, name, sourceRate, warnings, out var graphSourceIn, out var exactSourceIn);
        var sourceIn = exactSourceIn ? graphSourceIn!.Value : Number(entry, "pproTicksIn") is >= 0 and var ticks
            ? new Rational(ticks, PremiereTicksPerSecond)
            : graphSourceIn ?? AtFrame(Math.Max(0, Number(entry, "in") ?? 0), sourceRate) * speed;
        var transitionOffset = AtFrame(headAdvance, sequenceRate);
        sourceIn += transitionOffset * speed;
        // Motion and opacity keyframes use the retimed clip frame numbers, not pproTicksIn.
        var keyOrigin = speed == Rational.One ? sourceIn :
            AtFrame(Math.Max(0, Number(entry, "in") ?? 0), sourceRate) + transitionOffset;

        var clip = new Clip
        {
            Name = name, TrackId = track.Id, TimelineStart = AtFrame(start.Value, sequenceRate), Duration = duration,
            SourceIn = sourceIn, Speed = speed, Enabled = !IsFalse(entry.Element("enabled"))
        };
        if (entry.Elements("marker").Any()) warnings.Add("Se importaron los marcadores del montaje. Los marcadores de clip requieren revisión.");
        if (child != null)
        {
            references.Add(clip, child);
            if (track.Kind == "audio" && PremiereStereoOutput(trackNode) is { } side)
                clip.AudioChannelRouting = side == 1 ? new(0, null) : new(null, 1);
            var format = child.Element("media")?.Element("video")?.Element("format")?.Element("samplecharacteristics");
            var nestedStream = new StreamInfo { Kind = track.Kind, Width = PositiveInt(format, "width"), Height = PositiveInt(format, "height") };
            PremiereXmlAdjustments.Read(entry, sequence, nestedStream, sourceRate, keyOrigin, clip, warnings, fromPremiere);
            return clip;
        }
        if (entry.Name == "generatoritem" || entry.Element("sequence") != null)
            warnings.Add("Los generadores y referencias anidadas sin definición se conservan como medios desconectados.");

        var expectedPath = LocalMediaPath(file?.Element("pathurl")?.Value);
        var assetName = Name(file, name);
        if (expectedPath == null)
        {
            var missingFolder = Path.Combine(_directory, ".medios-premiere-sin-ruta",
                Guid.NewGuid().ToString("N"));
            var leaf = Path.GetFileName(assetName.Replace('/', '_').Replace('\\', '_'));
            expectedPath = Path.Combine(missingFolder, SafeFileName(leaf));
        }
        var assetKey = fileId != null && file?.Element("pathurl") == null ? "id:" + fileId : expectedPath;
        if (!assets.TryGetValue(assetKey, out var asset))
        {
            asset = new Asset
            {
                Id = Guid.NewGuid().ToString("N"), Name = assetName, Source = new MediaSource { Uri = expectedPath },
                Representations = [new MediaRepresentation { Locator = new Locator(expectedPath) }]
            };
            assets.Add(assetKey, asset);
            project.Assets.Add(asset);
        }

        var still = track.Kind == "video" && (IsTrue(entry.Element("stillframe")) || IsTrue(file?.Element("stillframe")) ||
            Path.GetExtension(expectedPath).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".webp" or ".bmp");
        var kind = still ? "image" : track.Kind;
        var fileMedia = file?.Element("media");
        var streamInfo = fileMedia?.Element(track.Kind)?.Element("samplecharacteristics");
        var audio = fileMedia?.Element("audio");
        var audioTracks = audio?.Elements("track").ToArray() ?? [];
        var sourceTrack = PositiveInt(entry.Element("sourcetrack"), "trackindex");
        var sourceChannels = PositiveInt(audio, "channelcount");
        var ordinal = kind == "audio" && audioTracks.Length > 1 ? Math.Min(sourceTrack ?? 1, audioTracks.Length) - 1 : 0;
        AudioChannelRouting? routing = null;
        if (kind == "audio" && PremiereStereoOutput(trackNode) is { } output)
        {
            int? selected = sourceTrack - 1;
            if (audioTracks.Length > 1)
            {
                var remaining = selected;
                selected = null;
                for (var audioOrdinal = 0; audioOrdinal < audioTracks.Length; audioOrdinal++)
                {
                    var count = PositiveInt(audioTracks[audioOrdinal], "channelcount") ?? 1;
                    if (remaining >= 0 && remaining < count)
                    {
                        ordinal = audioOrdinal;
                        selected = remaining;
                        break;
                    }
                    remaining -= count;
                }
            }
            // Premiere writes the right half of a mono source placed in stereo as track index 2.
            else if (fromPremiere && sourceChannels == 1 && output == 2 && selected == 1 &&
                (string?)entry.Attribute("premiereChannelType") == "stereo") selected = 0;
            else if (sourceChannels == null || selected >= sourceChannels) selected = null;
            routing = output == 1 ? new(selected, null) : new(null, selected);
            if (selected == null)
                warnings.Add($"«{name}» tiene un canal estéreo sin identificar. Selecciona su origen en Controles de medio → Audio.");
        }
        if (kind == "audio" && sourceTrack > 1 && ordinal == 0 && routing == null)
            warnings.Add("Algunos canales de audio comparten el archivo de origen. Revisa el enrutamiento de canales.");
        var stream = asset.Streams.Find(s => s.Kind == kind && s.Ordinal == ordinal);
        if (stream == null)
        {
            stream = new StreamInfo
            {
                Id = Guid.NewGuid().ToString("N"), Kind = kind, Ordinal = ordinal,
                NominalFps = ReadRate(streamInfo) ?? ReadRate(file) ?? sourceRate,
                Width = PositiveInt(streamInfo, "width"), Height = PositiveInt(streamInfo, "height"),
                Channels = audioTracks.Length > 1 ? PositiveInt(audioTracks[ordinal], "channelcount") : sourceChannels,
                SampleRate = PositiveInt(streamInfo, "samplerate")
            };
            asset.Streams.Add(stream);
        }
        var sourceEnd = still ? Rational.One : sourceIn + duration * speed;
        if (Number(file, "duration") is > 0 and var frames)
        {
            var declaredDuration = AtFrame(frames, ReadRate(file) ?? sourceRate);
            if (declaredDuration > sourceEnd) sourceEnd = declaredDuration;
        }
        if (sourceEnd > stream.Duration) stream.Duration = sourceEnd;
        clip.AssetId = asset.Id;
        clip.StreamId = stream.Id;
        clip.AudioChannelRouting = routing;
        PremiereXmlAdjustments.Read(entry, sequence, stream, sourceRate, keyOrigin, clip, warnings, fromPremiere);
        return clip;
    }

    private static string? ExplodedStereoSide(XElement track) =>
        (string?)track.Attribute("premiereTrackType") == "Stereo" &&
        (string?)track.Attribute("totalExplodedTrackCount") == "2"
            ? (string?)track.Attribute("currentExplodedTrackIndex") : null;

    private static int? PremiereStereoOutput(XElement track)
    {
        int? output = ExplodedStereoSide(track) switch
        {
            "0" => PositiveInt(track, "outputchannelindex") ?? 1,
            "1" => PositiveInt(track, "outputchannelindex") ?? 2,
            _ => null
        };
        return output is 1 or 2 ? output : null;
    }

    private static void ConsolidateStereoTracks(Sequence sequence, XElement? audio, Dictionary<Clip, XElement> references)
    {
        var sourceTracks = audio?.Elements("track").ToArray() ?? [];
        var tracks = sequence.Tracks.Where(track => track.Kind == "audio").ToArray();
        var clips = sequence.Clips.ToLookup(clip => clip.TrackId);
        var groups = sequence.LinkGroups.SelectMany(group => group.ClipIds.Select(id => (id, group)))
            .ToDictionary(entry => entry.id, entry => entry.group);
        var removed = new HashSet<string>();

        for (var i = 0; i + 1 < sourceTracks.Length; i++)
        {
            var first = sourceTracks[i];
            var second = sourceTracks[i + 1];
            if (ExplodedStereoSide(first) != "0" || ExplodedStereoSide(second) != "1" ||
                PremiereStereoOutput(first) is not { } firstOutput ||
                PremiereStereoOutput(second) != 3 - firstOutput ||
                !NeutralStereoTrack(first) || !NeutralStereoTrack(second) ||
                (string?)first.Element("name") != (string?)second.Element("name") ||
                tracks[i].Enabled != tracks[i + 1].Enabled || tracks[i].Locked != tracks[i + 1].Locked)
                continue;

            var firstClips = clips[tracks[i].Id].ToLookup(Key);
            var secondClips = clips[tracks[i + 1].Id].ToLookup(Key);
            foreach (var slot in secondClips)
            {
                var candidates = firstClips[slot.Key];
                if (candidates.Count() != 1 || slot.Count() != 1)
                    continue;
                var keep = candidates.Single();
                var drop = slot.Single();
                if (keep.AudioChannelRouting is not { } a || drop.AudioChannelRouting is not { } b ||
                    (a.Left ?? b.Left) is not { } left || (a.Right ?? b.Right) is not { } right)
                    continue;
                keep.AudioChannelRouting = new(left, right);
                removed.Add(drop.Id);
                if (groups.TryGetValue(drop.Id, out var group)) group.ClipIds.Remove(drop.Id);
            }

            if (clips[tracks[i + 1].Id].All(clip => removed.Contains(clip.Id)))
                sequence.Tracks.Remove(tracks[i + 1]);
            i++;
        }

        sequence.Clips.RemoveAll(clip => removed.Contains(clip.Id));
        sequence.LinkGroups.RemoveAll(group => group.ClipIds.Count < 2);
        var order = 0;
        for (var i = 0; i < sourceTracks.Length; i++)
        {
            if (!sequence.Tracks.Contains(tracks[i])) continue;
            tracks[i].Order = order++;
            if (string.IsNullOrWhiteSpace((string?)sourceTracks[i].Element("name"))) tracks[i].Name = "A" + order;
        }

        (string Asset, string Stream, XElement? Child, Rational Start, Rational In, Rational Duration, Rational Speed,
            bool Enabled, double Gain, string? Group) Key(Clip clip)
            => (clip.AssetId, clip.StreamId, references.GetValueOrDefault(clip), clip.TimelineStart, clip.SourceIn,
                clip.Duration, clip.Speed, clip.Enabled, clip.GainDb, groups.GetValueOrDefault(clip.Id)?.Id);
    }

    private static bool NeutralStereoTrack(XElement track) =>
        (string?)track.Attribute("PannerCurrentValue") is null or "0.5" &&
        (string?)track.Attribute("PannerStartKeyframe") is null or "-91445760000000000,0.5,0,0,0,0,0,0" &&
        !track.Elements("filter").Any(PremiereXmlAdjustments.IsActiveFilter) &&
        track.Descendants("filter").All(filter => !PremiereXmlAdjustments.IsActiveFilter(filter) ||
            PremiereXmlAdjustments.TryAudioLevel(filter, out _) || PremiereXmlTimeRemap.TryReadConstant(filter, out _)) &&
        !track.Elements("transitionitem").Any();

    private static void RestoreLinks(Sequence sequence, List<ImportedClip> items, HashSet<string> warnings)
    {
        var byId = items.Where(item => item.Node.Attribute("id") != null)
            .GroupBy(item => item.Node.Attribute("id")!.Value, StringComparer.Ordinal)
            .Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => group.Single(), StringComparer.Ordinal);
        var byPosition = items.ToDictionary(item => (item.Kind, item.Track, item.Index));
        var neighbours = items.ToDictionary(item => item.Clip.Id, _ => new HashSet<string>(StringComparer.Ordinal));
        foreach (var item in items)
        foreach (var link in item.Node.Elements("link"))
        {
            var id = link.Element("linkclipref")?.Value;
            ImportedClip? other = null;
            if (!string.IsNullOrWhiteSpace(id)) byId.TryGetValue(id, out other);
            if (other == null && link.Element("mediatype")?.Value is { } kind &&
                PositiveInt(link, "trackindex") is { } track && PositiveInt(link, "clipindex") is { } index)
                byPosition.TryGetValue((kind, track, index), out other);
            if (other == null) { warnings.Add("Algunos vínculos apuntan a clips ausentes."); continue; }
            if (other.Clip.Id == item.Clip.Id) continue;
            neighbours[item.Clip.Id].Add(other.Clip.Id);
            neighbours[other.Clip.Id].Add(item.Clip.Id);
        }
        var visited = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (!visited.Add(item.Clip.Id)) continue;
            var pending = new Queue<string>();
            var group = new LinkGroup();
            pending.Enqueue(item.Clip.Id);
            while (pending.TryDequeue(out var id))
            {
                group.ClipIds.Add(id);
                foreach (var other in neighbours[id])
                    if (visited.Add(other)) pending.Enqueue(other);
            }
            if (group.ClipIds.Count > 1) sequence.LinkGroups.Add(group);
        }
    }

    private string? LocalMediaPath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var raw = value.Trim();
        if (Path.IsPathFullyQualified(raw) && !raw.StartsWith(@"\\", StringComparison.Ordinal))
            return Path.GetFullPath(raw);
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri))
            return Path.GetFullPath(Path.Combine(_directory, raw));
        if (!uri.IsFile || !uri.IsLoopback) return null;
        // Premiere uses file://localhost/C%3a/...; Uri.LocalPath may treat
        // that authority as a UNC share and the drive letter as a directory.
        var local = Uri.UnescapeDataString(uri.AbsolutePath);
        if (OperatingSystem.IsWindows())
        {
            if (local.StartsWith('/')) local = local[1..];
            if (local.Length < 3 || !char.IsAsciiLetter(local[0]) ||
                local[1] is not (':' or '|') || local[2] != '/') return null;
            local = local[0] + ":" + local[2..];
        }
        return Path.GetFullPath(local);
    }

    private static string SafeFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "." or "..") return "Medio";
        var invalid = Path.GetInvalidFileNameChars();
        return new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
    }

    private static long? CutAt(XElement? transition, Rational rate)
    {
        if (Number(transition, "start") is not { } start || Number(transition, "end") is not { } end || end < start)
            return null;
        if (Number(transition, "cutPointTicks") is { } ticks)
        {
            var frames = new Rational(ticks, PremiereTicksPerSecond) * rate;
            if (frames.D == 1 && frames.N >= 0 && frames.N <= end - start) return start + frames.N;
            if (frames.D == 1 && frames.N >= start && frames.N <= end) return frames.N;
        }
        return transition!.Element("alignment")?.Value.ToLowerInvariant() switch
        {
            "start" or "start-black" => start,
            "end" or "end-black" => end,
            _ => start + (end - start) / 2
        };
    }

    private static Rational? ReadRate(XElement? node)
    {
        var rate = node?.Element("rate");
        return PositiveInt(rate, "timebase") is { } nominal
            ? IsTrue(rate!.Element("ntsc")) ? new Rational(nominal * 1000L, 1001) : new Rational(nominal, 1)
            : null;
    }

    private static Rational AtFrame(long frame, Rational fps) => new Rational(frame, 1) / fps;
    private static string Name(XElement? node, string fallback) =>
        node?.Element("name")?.Value.Trim() is { Length: > 0 } name ? name : fallback;
    private static bool IsTrue(XElement? node) => string.Equals(node?.Value.Trim(), "TRUE", StringComparison.OrdinalIgnoreCase);
    private static bool IsFalse(XElement? node) => string.Equals(node?.Value.Trim(), "FALSE", StringComparison.OrdinalIgnoreCase);
    private static long? Number(XElement? node, string name) =>
        long.TryParse(node?.Element(name)?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : null;
    private static int? PositiveInt(XElement? node, string name) =>
        Number(node, name) is > 0 and <= int.MaxValue and var number ? (int)number : null;
}

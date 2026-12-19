using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using Prometheus.Core.Model;
using Prometheus.Core.Primitives;
using Prometheus.Core.Timeline;

namespace Prometheus.Core.Storage;

/// <summary>Writes the editable subset of the project format used by Premiere Pro 24.6.</summary>
public static partial class PremiereProjectExport
{
    private const string VideoType = "228cda18-3625-4d2d-951e-348879e4ed93";
    private const string AudioType = "80b8e3d5-6dca-4195-aefb-cb5f407ab009";
    private const string DataType = "d8143ffe-eec4-4d2a-a909-d5f7bf094dc5";
    private const string Stereo = """[{"channellabel":100},{"channellabel":101}]""";
    private const string Mono = """[{"channellabel":200}]""";
    private const string ColorSettings =
        """{"autoToneMapEnabled":true,"enableLogColorManagement":2,"graphicsWhiteLuminance":203,"lutInterpolationMethod":1}""";

    public static IReadOnlyList<string> Write(Project project, string? projectPath, string destination,
        IReadOnlyList<int>? montageIndexes = null, bool keepTransitions = false)
    {
        var active = project.ActiveSequence ?? throw new InvalidOperationException("No hay montaje activo.");
        var indexes = montageIndexes?.Distinct().Order().ToArray() ?? [project.Sequences.IndexOf(active)];
        if (indexes.Length == 0 || indexes[0] < 0 || indexes[^1] >= project.Sequences.Count)
            throw new ArgumentOutOfRangeException(nameof(montageIndexes), "Selecciona montajes válidos para exportar.");
        var montages = indexes.Select(index => project.Sequences[index]).ToArray();
        var openingMontage = montages.Contains(active) ? active : montages[0];
        var writer = new Writer(project, projectPath, destination, openingMontage, keepTransitions);
        if (montageIndexes == null && project.Sequences.Count > 1)
            writer.Warnings.Add("Se exportó el montaje activo.");
        var document = writer.Create(montages);
        var temporaryPath = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temporaryPath, FileMode.CreateNew))
            using (var gzip = new GZipStream(file, CompressionLevel.Optimal))
                document.Save(gzip);
            File.Move(temporaryPath, destination, overwrite: true);
            return writer.Warnings.ToArray();
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    private sealed partial class Writer(Project project, string? projectPath, string destination, Sequence openingMontage, bool keepTransitions)
    {
        private readonly XElement _root = new("PremiereData", new XAttribute("Version", 3));
        private readonly List<XElement> _bin = [];
        private readonly Dictionary<string, Asset> _assets = project.Assets.ToDictionary(asset => asset.Id);
        private readonly Dictionary<string, Medium> _media = new(StringComparer.Ordinal);
        private readonly HashSet<string> _sequenceNames = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<(string Asset, string Stream), long> _sourceEnds = [];
        private int _nextId;

        private sealed record Source(StreamInfo Stream, XElement Node, long Duration);
        private sealed record Medium(XElement Master, XElement Markers, Source? Picture, Source? Sound);
        public HashSet<string> Warnings { get; } = new(StringComparer.Ordinal);

        public XDocument Create(IReadOnlyList<Sequence> montages)
        {
            _sequenceNames.UnionWith(montages.Select(montage => montage.Name));
            foreach (var montage in montages) MeasureSources(montage.Clips, 0);

            // Premiere's global graph contains both numeric object IDs and persistent UUIDs.
            var header = Object("Project", "62ad66dd-0dcd-42da-a660-6d8fbde94876", 42);
            _root.AddFirst(Ref("Project", header));
            var sequences = montages.ToDictionary(montage => montage, _ => NewSequence());
            foreach (var montage in montages)
                WriteSequence(montage, sequences[montage], 0);
            var bin = Unique("RootProjectItem", "1c307a89-9318-47d7-a583-bf2553736543", 1,
                V("ProjectItem", 1, V("Node", 1, E("ID", 1000000)), E("Name", "Root Bin")),
                V("ProjectItemContainer", 1, Refs("Items", "Item", _bin)));
            WriteHeader(header, sequences[openingMontage], bin);
            return new XDocument(new XDeclaration("1.0", "utf-8", null), _root);
        }

        private XElement NewSequence() => Unique("Sequence", "6a15d903-8739-11d5-af2d-9b7855ad8974", 11);

        private Medium? WriteSequence(Sequence montage, XElement sequence, int depth)
        {
            var frame = FrameTicks(montage.Fps);
            var sample = SampleTicks(montage);
            var placements = new Dictionary<string, XElement>(StringComparer.Ordinal);
            var clipsByTrack = montage.Clips.ToLookup(clip => clip.TrackId);
            var links = ClipLinkOperations.Normalize(montage, out var repaired);
            if (repaired) Warnings.Add(ClipLinkOperations.ExportWarning(montage));
            var groups = ClipLinkOperations.Index(links);
            var nested = new PremiereNestedExport(montage, _sequenceNames, groups);
            var children = new Dictionary<Sequence, Medium?>();
            var lanes = new List<(Track Track, List<XElement> Items)>();
            var video = new List<XElement>();
            var audio = new List<XElement>();
            var solo = montage.Tracks.Any(track => track.Kind == "audio" && track.Enabled && track.Solo);

            if (montage.Tracks.Any(track => track.Role == "subtitle" && clipsByTrack[track.Id].Any()))
                Warnings.Add("Los subtítulos se pueden exportar con la opción XML y su archivo SRT.");
            if (montage.MasterGainDb != 0 || montage.Tracks.Any(track => track.GainDb != 0 || track.Balance != 0 ||
                    track.Effects.Any(effect => effect.Enabled)))
                Warnings.Add("Los efectos y los ajustes de mezcla requieren revisión en Premiere.");

            foreach (var track in montage.Tracks.OrderBy(track => track.Order))
            {
                if (track.Role == "subtitle" || track.Kind is not ("video" or "audio")) continue;
                var isAudio = track.Kind == "audio";
                var items = new List<XElement>();
                foreach (var clip in clipsByTrack[track.Id].OrderBy(clip => clip.TimelineStart))
                {
                    if (clip.Duration.N <= 0) continue;
                    var entry = clip.NestedContent == null ? ResolveMedia(clip, isAudio) : ResolveChild(clip);
                    var source = isAudio ? entry?.Sound : entry?.Picture;
                    if (entry == null || source == null)
                    {
                        if (clip.NestedContent != null)
                            Warnings.Add($"«{clip.Name}» tiene un componente anidado que no se pudo exportar.");
                        continue;
                    }
                    var item = Placement(montage, clip, entry, source, isAudio);
                    items.Add(item);
                    placements.Add(clip.Id, item);
                }

                lanes.Add((track, items));
            }
            if (placements.Count == 0 && montage.Clips.Count > 0)
            {
                if (depth == 0)
                    throw new InvalidDataException($"«{montage.Name}» no contiene cortes exportables como PRPROJ. Prueba XML con medios renderizados.");
                sequence.Remove();
                return null;
            }

            var editable = montage.VideoTransitions.Select(transition => keepTransitions
                    ? PremiereTransitions.EditableCut(project, montage, transition) : null)
                .OfType<PremiereTransitions.Cut>()
                .Where(cut => placements.ContainsKey(cut.Left.Id) && placements.ContainsKey(cut.Right.Id)).ToArray();
            if (editable.Length != montage.VideoTransitions.Count || montage.AudioTransitions.Count > 0)
                Warnings.Add($"«{montage.Name}» incluye transiciones exportadas como cortes.");

            var hasPicture = lanes.Any(lane => lane.Track.Kind == "video" && lane.Items.Count > 0);
            var hasSound = lanes.Any(lane => lane.Track.Kind == "audio" && lane.Items.Count > 0);
            foreach (var (track, items) in lanes)
            {
                var isAudio = track.Kind == "audio";
                var tracks = isAudio ? audio : video;
                var transitions = editable.Where(cut => cut.Left.TrackId == track.Id).OrderBy(cut => cut.Start)
                    .Select(cut => VideoTransition(cut, montage.Fps)).ToArray();
                tracks.Add(Track(track, tracks.Count, items, track.Enabled && (!isAudio || !solo || track.Solo), sample, transitions));
            }
            if (video.Count == 0) video.Add(Track(new Track(), 0, [], true, sample));
            if (audio.Count == 0) audio.Add(Track(new Track { Name = "A1", Kind = "audio" }, 0, [], true, sample));

            var end = placements.Values.Select(item => (long)item.Element("ClipTrackItem")!.Element("TrackItem")!.Element("End")!)
                .DefaultIfEmpty(0).Max();
            var markers = Markers(montage.Markers);
            var videoGroup = Object("VideoTrackGroup", "9e9abf7a-0918-49c2-91ae-991b5dde77bb", 13,
                TrackGroup(video, frame, 1), E("FrameRect", Rect(montage.Width, montage.Height)),
                E("ColorManagementSettings", ColorSettings), E("PixelAspectRatio", "1,1"),
                E("WorkingColorSpace", """{"baseColorProfile":{"colorProfileName":"BT.709 RGB Full"},"baseProfileType":1}"""),
                E("FieldType", 0), E("AllowLinearCompositing", true));
            var audioGroup = Object("AudioTrackGroup", "9b9238b9-53a8-4cc3-b03f-b36246d052e6", 6,
                TrackGroup(audio, sample, 2), Ref("MasterTrack", AudioMix(audio, sample)), E("AutomationSafeFlags", 0),
                E("NumAdaptiveChannels", 2), E("ID", Guid.NewGuid()));
            var dataGroup = Object("DataTrackGroup", "b714b71d-6838-48dd-9b77-db19088ced7e", 1, TrackGroup([], frame, 1));
            sequence.Add(V("Node", 1, V("Properties", 1,
                    E("MZ.Sequence.EditingModeGUID", "9678af98-a7b7-4bdb-b477-7ac9c8df4a4e"),
                    E("MZ.Sequence.PreviewRenderingPresetPath", @"EncoderPresets\SequencePreview\9678af98-a7b7-4bdb-b477-7ac9c8df4a4e\QuickTime.epr"),
                    E("MZ.Sequence.PreviewRenderingPresetCodec", 1919706400),
                    E("MZ.Sequence.PreviewRenderingClassID", 1061109567), E("MZ.Sequence.AudioTimeDisplayFormat", 200),
                    E("MZ.Sequence.PreviewFrameSizeWidth", montage.Width), E("MZ.Sequence.PreviewFrameSizeHeight", montage.Height),
                    E("MZ.Sequence.VideoTimeDisplayFormat", 108), E("Monitor.ProgramZoomOut", end),
                    E("MZ.WorkInPoint", 0), E("MZ.WorkOutPoint", end))),
                MarkerOwner(markers), Links(links, placements), V("TrackGroups", 1,
                    GroupEntry(videoGroup, VideoType, 0), GroupEntry(audioGroup, AudioType, 1), GroupEntry(dataGroup, DataType, 2)),
                E("Name", montage.Name), E("PreviewFormatIdentifier", Guid.NewGuid()));

            var picture = new Source(new StreamInfo { Kind = "video", Width = montage.Width, Height = montage.Height, NominalFps = montage.Fps },
                SequenceSource(sequence, false, end), end);
            var sound = new Source(new StreamInfo { Kind = "audio", Channels = 2, SampleRate = montage.MixSampleRate },
                SequenceSource(sequence, true, end), end);
            var master = AddMaster(montage.Name, picture, sound, markers, isSequence: true);
            return new Medium(master, markers, hasPicture ? picture : null, hasSound ? sound : null);

            Medium? ResolveChild(Clip clip)
            {
                var child = nested.ChildFor(clip);
                if (!children.TryGetValue(child, out var medium))
                {
                    medium = WriteSequence(child, NewSequence(), depth + 1);
                    children.Add(child, medium);
                }
                return medium;
            }
        }

        private void MeasureSources(IEnumerable<Clip> clips, int depth)
        {
            if (depth >= NestedMediaOperations.MaxDepth)
                throw new InvalidDataException("Demasiados niveles de medios anidados para exportar como PRPROJ.");
            foreach (var clip in clips)
            {
                if (clip.NestedContent is { } nested)
                    MeasureSources(nested.Clips, depth + 1);
                else
                {
                    var key = (clip.AssetId, clip.StreamId);
                    _sourceEnds[key] = Math.Max(_sourceEnds.GetValueOrDefault(key), Ticks(clip.SourceIn + clip.Duration * clip.Speed));
                }
            }
        }

        private Medium? ResolveMedia(Clip clip, bool audio)
        {
            if (!_assets.TryGetValue(clip.AssetId, out var asset) || asset.TextOverlay != null ||
                asset.Source.Kind is "mgt" or "generated" || PremiereXmlExport.ResolvePath(asset, projectPath) is not { } path)
            {
                Warnings.Add($"«{clip.Name}» requiere un medio local renderizado para exportarse como PRPROJ.");
                return null;
            }
            var picture = asset.Streams.Where(stream => stream.Kind is "video" or "image").MinBy(stream => stream.Ordinal);
            var sound = asset.Streams.Where(stream => stream.Kind == "audio").MinBy(stream => stream.Ordinal);
            if (sound?.Channels is > 2) sound = null;
            if ((audio ? sound : picture)?.Id != clip.StreamId)
            {
                Warnings.Add($"«{clip.Name}» usa un flujo de origen que requiere renderizarse por separado.");
                return null;
            }
            if (!_media.TryGetValue(asset.Id, out var medium))
            {
                medium = CreateMedium(asset, path, picture, sound);
                _media.Add(asset.Id, medium);
                if (!File.Exists(path)) Warnings.Add($"«{asset.Name}» requiere reenlace en Premiere.");
            }
            return medium;
        }

        private Medium CreateMedium(Asset asset, string path, StreamInfo? picture, StreamInfo? sound)
        {
            var relative = Path.GetRelativePath(Path.GetDirectoryName(Path.GetFullPath(destination))!, path);
            var media = Unique("Media", "7a5c103e-f3ac-4391-b6b4-7cc3d2f9a7ff", 28,
                Path.IsPathFullyQualified(relative) ? null : E("RelativePath", relative), E("FilePath", path),
                E("ImplementationID", "1fa18bfa-255c-44b1-ad73-56bcd99fceaf"), E("Title", asset.Name),
                E("FileKey", Guid.NewGuid()), E("ActualMediaFilePath", path));
            var markers = Markers([]);
            var video = picture == null ? null : CreateSource(picture);
            var audio = sound == null ? null : CreateSource(sound);
            var master = AddMaster(asset.Name, video, audio, markers);
            return new Medium(master, markers, video, audio);

            Source CreateSource(StreamInfo stream)
            {
                var duration = Math.Max(Ticks(stream.Duration), _sourceEnds.GetValueOrDefault((asset.Id, stream.Id)));
                var audio = stream.Kind == "audio";
                XElement nativeStream;
                if (audio)
                {
                    var rate = AudioFrame(stream);
                    nativeStream = Object("AudioStream", "0b5cf52f-2b85-4863-890b-8844b64ecfe9", 7,
                        E("AudioChannelLayout", Layout(stream)), E("FrameRate", rate), E("Duration", duration), E("SampleType", 7));
                    media.AddFirst(Ref("AudioStream", nativeStream));
                    media.Add(E("ConformedAudioRate", rate));
                }
                else
                {
                    nativeStream = Object("VideoStream", "a36e4719-3ec6-4a0c-ab11-8b4aab377aa5", 19,
                        E("FrameRate", PictureFrame(stream)), E("Duration", duration), E("FrameRect", PictureRect(stream)),
                        E("OriginalImageOrientationType", 1));
                    media.AddFirst(Ref("VideoStream", nativeStream));
                    if (stream.Kind == "image") media.Add(E("IsStill", true));
                }
                var source = Object(audio ? "AudioMediaSource" : "VideoMediaSource",
                    audio ? "f588da05-fc2a-4fbc-9383-74d653b379e3" : "e64ddf74-8fac-4682-8aa8-0e0ca2248949", 2,
                    V("MediaSource", 4, V("Content", 10), Ref("Media", media)), E("OriginalDuration", duration));
                return new Source(stream, source, duration);
            }
        }

        private XElement AddMaster(string name, Source? video, Source? audio, XElement markers, bool isSequence = false)
        {
            var label = isSequence ? 5 : 1;
            var laneClips = new List<XElement>();
            if (video != null) laneClips.Add(SourceClip(video, markers, false, label));
            if (audio != null) laneClips.Add(SourceClip(audio, markers, true, label));
            var info = Object("ClipLoggingInfo", "77ab7fdd-dcdf-465d-9906-7a330ca1e738", 9,
                isSequence ? null : E("ClipName", name),
                isSequence ? null : E("TimecodeFormat", 108),
                isSequence ? null : E("MediaInPoint", 0),
                isSequence ? null : E("MediaOutPoint", Math.Max(video?.Duration ?? 0, audio?.Duration ?? 0)),
                E("MediaFrameRate", isSequence ? long.MaxValue : video == null ? AudioFrame(audio?.Stream) : PictureFrame(video.Stream)));
            var master = Unique("MasterClip", "fb11c33a-b0a9-4465-aa94-b6d5db2628cf", 11,
                Ref("LoggingInfo", info),
                audio == null ? null : Refs("AudioComponentChains", "AudioComponentChain", [ClipAudioChain(audio.Stream)]),
                Refs("Clips", "Clip", laneClips),
                Ref("AudioClipChannelGroups", ChannelGroups(audio?.Stream)),
                E("Name", name), E("MasterClipChangeVersion", 1));
            if (audio != null && !isSequence && audio.Stream.Channels != 1)
                master.Add(E("DefMappingID", "0551e2a0-6da1-4691-800e-b3ded5ca94f7"));
            _bin.Add(Unique("ClipProjectItem", "cb4e0ed7-aca1-4171-8525-e3658dec06dd", 1,
                V("ProjectItem", 1, V("Node", 1, V("Properties", 1, E("project.icon.view.grid.order", _bin.Count),
                    E("Column.PropertyText.Label", "BE.Prefs.LabelColors." + label))), E("Name", name)),
                Ref("MasterClip", master)));
            return master;
        }

        private XElement Placement(Sequence montage, Clip clip, Medium medium, Source source, bool audio)
        {
            if (clip.Effects.Any(effect => effect.Enabled) ||
                (audio ? clip.Balance != 0 || clip.KeyframeTracks.Count > 0 : HasUnsupportedPictureAdjustments(clip)))
                Warnings.Add($"«{clip.Name}» tiene efectos o parámetros de clip que requieren revisión en Premiere.");

            var start = Ticks(clip.TimelineStart);
            var finish = Math.Max(start + 1, Ticks(clip.TimelineStart + clip.Duration));
            var inPoint = Ticks(clip.SourceIn);
            var outPoint = Math.Max(inPoint + 1, Ticks(clip.SourceIn + clip.Duration * clip.Speed));
            var cut = SourceClip(source, medium.Markers, audio, clip.NestedContent == null ? 1 : 5, (inPoint, outPoint), clip.Speed);
            var fitted = !audio && clip.NestedContent == null && clip.Visual.Framing == "fit";
            if (fitted) cut.Add(E("ScaleToFramePolicy", 1));
            if (audio && clip.AudioChannelRouting is { } routing &&
                routing != AudioChannelRouting.Original(source.Stream.Channels ?? 2))
                Warnings.Add("Las asignaciones personalizadas de canales se exportaron usando los canales de origen.");
            var sub = Object("SubClip", "e0c58dc9-dbdd-4166-aef7-5db7e3f22e84", 5, Ref("Clip", cut),
                Ref("MasterClip", medium.Master), E("OrigChGrp", 0), E("Name", clip.Name));
            var chain = audio ? ClipAudioChain(source.Stream, clip.GainDb) : VideoChain(montage, clip, source.Stream, fitted);
            var item = V("ClipTrackItem", 8, ComponentOwner(chain), V("TrackItem", 3,
                E("Start", start), E("End", finish)), Ref("SubClip", sub));
            if (!clip.Enabled) item.Add(E("IsMuted", true));
            return audio
                ? Object("AudioClipTrackItem", "064ec682-9ba6-11d5-af2d-9ca32c7d6164", 11, item,
                    E("PreRenderComponentChainHashVersion", 1), E("ID", Guid.NewGuid()))
                : Object("VideoClipTrackItem", "368b0406-29e3-4923-9fcd-094fbf9a1089", 6, item,
                    E("FrameRect", Rect(montage.Width, montage.Height)), E("PixelAspectRatio", "1,1"));
        }

        private XElement SourceClip(Source source, XElement markers, bool audio, int label, (long In, long Out)? range = null, Rational? speed = null)
        {
            var clip = V("Clip", 18, V("Node", 1, V("Properties", 1, E("asl.clip.label.name", "BE.Prefs.LabelColors." + label))),
                MarkerOwner(markers), Ref("Source", source.Node), E("ClipID", Guid.NewGuid()));
            if (speed is { } rate && rate != Rational.One)
                clip.Add(E("PlaybackSpeed", (decimal)rate.N / rate.D));
            if (range is { } time) clip.Add(E("InPoint", time.In), E("OutPoint", time.Out));
            if (!audio) return Object("VideoClip", "9308dbef-2440-4acb-9ab2-953b9a4e82ec", 11, clip);
            var channels = Enumerable.Range(0, ChannelCount(source.Stream)).Select(index =>
                Object("SecondaryContent", "f9d004b5-cb04-4e2f-af6f-64fadc2c4be9", 1,
                    Ref("Content", source.Node), E("ChannelIndex", index)));
            return Object("AudioClip", "b8830d03-de02-41ee-84ec-fe566dc70cd9", 8, clip,
                Refs("SecondaryContents", "SecondaryContentItem", channels), E("AudioChannelLayout", Layout(source.Stream)));
        }

        private XElement SequenceSource(XElement sequence, bool audio, long end) =>
            Object(audio ? "AudioSequenceSource" : "VideoSequenceSource",
                audio ? "e8d4cc83-38cb-491f-9d94-e5f7e3b205ee" : "4752dfa9-7a7e-4a3b-a25b-cafde1a8d036",
                audio ? 7 : 3, V("SequenceSource", 4, V("Content", 10), Ref("Sequence", sequence)), E("OriginalDuration", end));

        private XElement Markers(IEnumerable<SequenceMarker> entries)
        {
            var references = entries.OrderBy(marker => marker.Time).Select((marker, index) =>
            {
                var id = Guid.NewGuid();
                var details = new { mMarkerID = id, mName = marker.Name, mStartTime = new { ticks = Ticks(marker.Time) }, mType = "Comment" };
                var native = Object("Marker", "a45508e0-3ff7-4d04-90a7-2e0dfff4c910", 3,
                    E("DVAMarker", JsonSerializer.Serialize(new { DVAMarker = details })));
                return V("Marker", 1, new XAttribute("Index", index), E("First", id), Ref("Second", native));
            }).ToArray();
            return Object("Markers", "bee50706-b524-416c-9f03-b596ce5f6866", 4,
                references.Length == 0 ? null : V("Markers", 1, references), E("ByGUID", "byGUID"),
                E("LastMetadataState", Guid.Empty), E("LastContentState", Guid.Empty));
        }

        private XElement Links(IEnumerable<LinkGroup> groups, IReadOnlyDictionary<string, XElement> placements)
        {
            var links = new List<XElement>();
            foreach (var group in groups)
            {
                var items = group.ClipIds.Distinct().Select(id => placements.GetValueOrDefault(id)).OfType<XElement>().ToArray();
                if (items.Length < 2) continue;
                links.Add(Object("Link", "149d4ea5-a7d4-4b34-9bb7-16d783904bf2", 1,
                    V("TrackItemGroup", 1, Refs("TrackItems", "TrackItem", items))));
            }
            return V("PersistentGroupContainer", 1, V("LinkContainer", 1, Refs("Links", "Link", links)));
        }

        private static bool HasUnsupportedPictureAdjustments(Clip clip) =>
            clip.Visual.FlipX || clip.Visual.FlipY || clip.Visual.BlendMode != "normal" ||
            clip.SamMasks.Count > 0 || clip.SamMaskTracks.Count > 0 || clip.ShapeMask != null || clip.MaskLayers.Count > 0;

        private long PictureFrame(StreamInfo stream) => stream.NominalFps.N <= 0 ? FrameTicks(openingMontage.Fps) : FrameTicks(stream.NominalFps);
        private string PictureRect(StreamInfo stream) => Rect(stream.Width ?? openingMontage.Width, stream.Height ?? openingMontage.Height);
        private long AudioFrame(StreamInfo? stream) =>
            stream?.SampleRate is > 0 and var hz ? FrameTicks(new Rational(hz, 1)) : SampleTicks(openingMontage);
        private static long SampleTicks(Sequence montage) => FrameTicks(new Rational(montage.MixSampleRate, 1));
        private static string Rect(int width, int height) => FormattableString.Invariant($"0,0,{width},{height}");
        private static long Ticks(Rational time) => PremiereXmlExport.Frames(time, new Rational(PremiereXmlExport.TicksPerSecond, 1));
        private static long FrameTicks(Rational fps) => Math.Max(1, Ticks(Rational.One / fps));
    }
}

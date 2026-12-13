using System.Xml.Linq;
using Prometheus.Core.Model;
using Prometheus.Core.Primitives;

namespace Prometheus.Core.Storage;

public static partial class PremiereProjectExport
{
    private sealed partial class Writer
    {
        private void WriteHeader(XElement project, XElement sequence, XElement bin)
        {
            var video = Object("VideoSettings", "58474264-30c4-43a2-bba5-dc0812df8a3a", 9,
                E("FrameRate", FrameTicks(openingMontage.Fps)), E("FrameSize", Rect(openingMontage.Width, openingMontage.Height)), E("PixelAspectRatio", "1,1"),
                E("MaximumBitDepth", false));
            var audio = Object("AudioSettings", "6baf5521-b132-4634-840e-13cec5bc86a4", 7,
                E("ChannelType", 1), E("FrameRate", SampleTicks(openingMontage)));
            var videoCompile = Object("VideoCompileSettings", "db372db5-7de2-4d3c-98ae-f42659d77b22", 9,
                Ref("VideoSettings", video), E("Compressor", 1685288558), E("Depth", 24), E("Quality", 100));
            var audioCompile = Object("AudioCompileSettings", "34b10007-ab6d-49a7-bac5-7b60d919e387", 6,
                Ref("AudioSettings", audio), E("SampleType", 3), E("Compressor", 1380013856), E("Interleave", 1));
            var capture = Object("DummyCaptureSettings", "328c2aa2-47f9-4211-805b-b6a6dbd4ca29", 1);
            var defaultSequence = Object("DefaultSequenceSettings", "567bdf53-d6d9-4d61-b2f1-f4834bebea9b", 2,
                E("TotalVideoTracks", 1), E("DefaultAudioStandardStereoTracks", 1));
            var settings = Object("ProjectSettings", "50c16708-a1a1-4d2f-98d5-4e283ae28353", 20,
                Ref("VideoSettings", video), Ref("AudioSettings", audio), Ref("VideoCompileSettings", videoCompile),
                Ref("AudioCompileSettings", audioCompile), Ref("CaptureSettings", capture),
                Ref("DefaultSequenceSettings", defaultSequence), E("VideoTimeDisplay", 108), E("AudioTimeDisplay", 200),
                E("VideoTimeDisplayInitial", 108), E("ActionSafeWidth", 10), E("ActionSafeHeight", 10),
                E("TitleSafeWidth", 20), E("TitleSafeHeight", 20), E("ColorManagementSettings", ColorSettings),
                E("ColorAwareEffectsEnabled", 1));
            XElement Compile() => Object("CompileSettings", "18a35d66-597e-4157-b783-938b5bec3547", 4,
                Ref("VideoCompileSettings", videoCompile), Ref("AudioCompileSettings", audioCompile),
                E("ExportVideo", true), E("ExportAudio", true));

            var scratch = Object("ScratchDiskSettings", "4c6ed82b-a81c-4df1-8bd0-750504c4b560", 4,
                new[] { "AutoSave", "AudioPreview", "VideoPreview", "CapturedAudio", "CapturedVideo" }
                    .Select(kind => E(kind + "Location0", "SameAsProject")));
            var ingest = Object("IngestSettings", "2db8f76b-2c37-48ee-925d-9a4f7278152d", 2, E("Enabled", false));
            var workspace = Object("WorkspaceSettings", "c4372273-e1aa-4683-98aa-a2ceadf3066c", 1);
            project.Add(V("Node", 1, V("Properties", 1,
                    E("MZ.Project.GUID", Guid.NewGuid()), E("MZ.Project.ApplicationID", "Pro"),
                    E("MZ.PrefixKey.OpenSequenceGuidList.1", (string)sequence.Attribute("ObjectUID")!))),
                Ref("RootProjectItem", bin), Ref("ProjectSettings", settings), Ref("MovieCompileSettings", Compile()),
                Ref("StillCompileSettings", Compile()), Ref("AudioCompileSettings", Compile()),
                Ref("CustomCompileSettings", Compile()), Ref("VideoPreviewCompileSettings", Compile()),
                Ref("ScratchDiskSettings", scratch), Ref("IngestSettings", ingest), Ref("ProjectWorkspace", workspace),
                E("NextID", 1000001));
        }

        private XElement Track(Track track, int index, List<XElement> items, bool enabled, long sample,
            IReadOnlyList<XElement>? transitions = null)
        {
            var audio = track.Kind == "audio";
            var type = audio ? AudioType : VideoType;
            var lane = V("ClipTrack", 2, TrackState(track.Name, type, index, index + (audio ? 2 : 1), track.Locked, !enabled),
                V("ClipItems", 3, Refs("TrackItems", "TrackItem", items), E("MediaType", type), E("Index", index)),
                V("TransitionItems", 3, transitions is { Count: > 0 } ? Refs("TrackItems", "TrackItem", transitions) : null,
                    E("MediaType", type), E("Index", index)));
            return audio
                ? Unique("AudioClipTrack", "097f6203-99ae-11d5-84f2-8cf14bde7040", 6, lane, AudioTrack(false, sample), E("RecordChannel", 0))
                : Unique("VideoClipTrack", "f68dcd81-8805-11d5-af2d-9bfa89d4ddd4", 1, lane);
        }

        private XElement VideoTransition(PremiereTransitions.Cut cut, Rational rate)
        {
            var input = Object("VideoComponentParam", "2f2eb0a3-318c-4a93-99fc-f1d319edc864", 9,
                E("IsTimeVarying", false), E("ParameterControlType", 13), E("ParameterID", 1), E("Name", "Input"),
                E("StartKeyframe", "-91445760000000000,4294967293,0,0,0,0,0,0"), E("LowerBound", 0), E("UpperBound", uint.MaxValue));
            var filter = Object("VideoFilterComponent", "d10da199-beea-4dd1-b941-ed3a78766d50", 9,
                V("Component", 6, Refs("Params", "Param", [input]), E("Bypass", false), E("DisplayName", PremiereTransitions.DissolveName),
                    E("Intrinsic", false), E("ArchivedType", 0), E("ID", 0)),
                E("MatchName", PremiereTransitions.DissolveMatch), E("VideoFilterType", 2));
            var start = Ticks(new Rational(cut.Start, 1) / rate);
            var end = Ticks(new Rational(cut.End, 1) / rate);
            var alignment = Ticks(new Rational(cut.Pivot, 1) / rate) - start;
            return Object("VideoTransitionTrackItem", "3eeaed31-f78e-4144-b8e8-077656517181", 5,
                V("TransitionTrackItem", 3, V("TrackItem", 3, E("Start", start), E("End", end)),
                    E("DisplayName", PremiereTransitions.DissolveName), E("MatchName", PremiereTransitions.DissolveMatch),
                    E("Alignment", alignment), E("HasOutgoingClip", true), E("HasIncomingClip", true)),
                Ref("VideoFilterComponent", filter), E("StartPosition", "0.5,0.5"), E("EndPosition", "0.5,0.5"), E("CenterPosition", "0.5,0.5"),
                E("StartPercent", 0), E("EndPercent", 1), E("BorderWidth", 0), E("BorderColor", "0,0,0"),
                E("SwitchSources", false), E("Reverse", false), E("Direction", 0), E("AntiAliasQuality", 1));
        }

        private static XElement TrackState(string? name, string type, int index, int id, bool locked, bool muted) =>
            V("Track", 3, V("Node", 1, V("Properties", 1, E("TL.SQTrackShy", 0), E("TL.SQTrackExpandedHeight", 41),
                    string.IsNullOrWhiteSpace(name) ? null : E("MZ.TrackName", name))),
                E("IsLocked", locked), E("MediaType", type), E("Index", index),
                E("IsMuted", muted), E("IsSyncLocked", true), E("ID", id));

        private static XElement TrackGroup(List<XElement> tracks, long rate, int firstId) =>
            V("TrackGroup", 1, Refs("Tracks", "Track", tracks), E("FrameRate", rate), E("NextTrackID", tracks.Count + firstId));

        private static XElement GroupEntry(XElement group, string mediaType, int index) =>
            V("TrackGroup", 1, new XAttribute("Index", index), E("First", mediaType), Ref("Second", group));

        private XElement AudioMix(List<XElement> tracks, long sample)
        {
            var inlet = Object("AudioTrackInlet", "be3af080-e8c6-11d5-abc4-a1c6d5dee670", 3,
                Refs("Sources", "Source", tracks), AudioLayout(Stereo, 1, sample));
            return Object("AudioMixTrack", "4b1d8400-e89e-11d5-abc4-a1a13b1e80a0", 4,
                AudioTrack(true, sample), TrackState(null, AudioType, 0, 1, false, false), Ref("Inlet", inlet));
        }

        private XElement AudioTrack(bool master, long sample)
        {
            var volume = Object("AudioComponentParam", "a714635e-a628-4b27-9d59-77eba47dbc1a", 9,
                E("ParameterControlType", 2), E("UpperBound", 5.6234130859375), E("UnitsString", "dB"), E("Name", "Volume"));
            var mute = Object("AudioComponentParam", "32657501-3aa4-445f-a49b-d09ecb9fa1ae", 9,
                E("ParameterControlType", 4), E("Name", "Mute"));
            var fader = Object("AudioFader", "1a38c583-ed5c-11d5-abc4-c1cbf61ec590", 3,
                MixerComponent(1, 1, sample, Refs("Params", "Param", [volume, mute])));
            var meter = Object("AudioMeter", "72ea4700-f615-11d5-abc4-c186585e63e0", 2, MixerComponent(2, 2, sample));
            var chain = Object("AudioComponentChain", "3cb131d1-d3c0-47ae-a19a-bdf75ea11674", 3,
                V("ComponentChain", 3, Refs("Components", "Component", [fader, meter])),
                AudioLayout(Stereo, 1, sample), E("AutomationMode", 1));
            var pan = Object("DefaultPanProcessor", "33a94282-ee2c-11d5-abc4-c1cd7f9e3c10", 2,
                V("PanProcessor", 3, MixerComponent(0, 4294967280, sample)),
                E("DefaultPannerInputChannelType", 1), E("DefaultPannerOutputChannelType", 1));
            return V("AudioTrack", 11, ComponentOwner(chain), Ref("Panner", pan), E("ChannelType", 1), E("FrameRate", sample),
                E("AutomationMode", 1), E("NextPannerID", 4294967279), E("Solo", 0), E("MutedBySolo", 0),
                E("SubType", master ? 3 : 1), E("Assign", master ? 0 : 1), E("ID", Guid.NewGuid()));
        }

        private XElement MixerComponent(int type, uint id, long sample, XElement? parameters = null) =>
            V("AudioComponent", 3, V("Component", 6, parameters, E("Bypass", false), E("Intrinsic", false),
                E("ArchivedType", 0), E("ID", id)), AudioLayout(Stereo, 1, sample), E("AudioComponentType", type));

        private XElement ClipAudioChain(StreamInfo stream, double gain = 0) => Object("AudioComponentChain", "3cb131d1-d3c0-47ae-a19a-bdf75ea11674", 3,
            gain == 0 ? E("DefaultVol", true) : null, E("DefaultVolumeComponentID", 1), E("DefaultChannelVolumeComponentID", 2),
            V("ComponentChain", 3, gain == 0 ? null : Refs("Components", "Component", [ClipVolume(stream, gain)])),
            AudioLayout(Layout(stream), ChannelType(stream), AudioFrame(stream)), E("AutomationMode", 1));

        private XElement ChannelGroups(StreamInfo? stream)
        {
            var group = Object("ClipChannelGroupVectorSerializer", "a3127a8c-95d4-456e-a7f5-171b3f922426", 1);
            if (stream == null) return group;
            var channels = Enumerable.Range(0, ChannelCount(stream)).Select(index =>
                Object("ClipChannelSerializer", "5c89aa7a-89a6-4483-becd-f2b1def42316", 1,
                    E("SourceClipIndex", 0), E("mSourceChannelIndex", index)));
            var vector = Object("ClipChannelVectorSerializer", "333d203b-3a53-4195-8894-fc7523ff3dc7", 1,
                Refs("ClipChannels", "ClipChannelItem", channels), E("ChannelType", ChannelType(stream)));
            group.Add(Refs("ClipChannelVectors", "ClipChannelVectorItem", [vector]));
            return group;
        }

        private static int ChannelCount(StreamInfo stream) => stream.Channels == 1 ? 1 : 2;
        private static int ChannelType(StreamInfo stream) => ChannelCount(stream) == 1 ? 0 : 1;
        private static string Layout(StreamInfo stream) => ChannelCount(stream) == 1 ? Mono : Stereo;
        private static XElement[] AudioLayout(string layout, int type, long rate) =>
            [E("AudioChannelLayout", layout), E("ChannelType", type), E("FrameRate", rate)];
        private static XElement MarkerOwner(XElement markers) => V("MarkerOwner", 1, Ref("Markers", markers));
        private static XElement ComponentOwner(XElement chain) => V("ComponentOwner", 1, Ref("Components", chain));

        private XElement Object(string tag, string classId, int version, params object?[] contents) =>
            Add(tag, "ObjectID", ++_nextId, classId, version, contents);

        private XElement Unique(string tag, string classId, int version, params object?[] contents) =>
            Add(tag, "ObjectUID", Guid.NewGuid(), classId, version, contents);

        private XElement Add(string tag, string key, object id, string classId, int version, object?[] contents)
        {
            var element = new XElement(tag, new XAttribute(key, id), new XAttribute("ClassID", classId),
                new XAttribute("Version", version), contents);
            _root.Add(element);
            return element;
        }

        private static XElement E(string name, object value) => new(name, value);
        private static XElement V(string name, int version, params object?[] contents) =>
            new(name, new XAttribute("Version", version), contents);

        private static XElement Ref(string name, XElement target, int? index = null)
        {
            var persistent = target.Attribute("ObjectUID");
            return new XElement(name, index == null ? null : new XAttribute("Index", index),
                persistent == null ? new XAttribute("ObjectRef", (string)target.Attribute("ObjectID")!) :
                    new XAttribute("ObjectURef", persistent.Value));
        }

        private static XElement Refs(string name, string entry, IEnumerable<XElement> targets) =>
            V(name, 1, targets.Select((target, index) => Ref(entry, target, index)));
    }
}

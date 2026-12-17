using System.IO.Compression;
using System.Text;
using Prometheus.Core.Model;
using Prometheus.Core.Primitives;
using Prometheus.Core.Storage;
using Prometheus.Core.Timeline;

namespace Prometheus.UnitTests;

public sealed class PremiereProjectImportTests
{
    [Fact]
    public void ReadsCompressedNativeProjectAndPreservesTimeLinksChannelsAndMarkers()
    {
        var directory = Directory.CreateTempSubdirectory("premiere-native-");
        try
        {
            var media = Path.Combine(directory.FullName, "clip estéreo.mp4");
            File.WriteAllBytes(media, [1]);
            var file = Path.Combine(directory.FullName, "Montaje.prproj");
            using (var output = File.Create(file))
            using (var gzip = new GZipStream(output, CompressionMode.Compress))
            using (var writer = new StreamWriter(gzip, new UTF8Encoding(false)))
                writer.Write("""
                    <PremiereData Version="3">
                      <Project ObjectID="1" Version="42"/>
                      <Sequence ObjectUID="seq"><Name>Montaje nativo</Name>
                        <TrackGroups><TrackGroup Index="0"><Second ObjectRef="2"/></TrackGroup>
                          <TrackGroup Index="1"><Second ObjectRef="3"/></TrackGroup></TrackGroups>
                        <PersistentGroupContainer><LinkContainer><Links><Link ObjectRef="12"/></Links></LinkContainer></PersistentGroupContainer>
                        <MarkerOwner><Markers ObjectRef="13"/></MarkerOwner>
                      </Sequence>
                      <Sequence ObjectUID="alternate"><Name>Corte alternativo</Name>
                        <TrackGroups><TrackGroup Index="0"><Second ObjectRef="21"/></TrackGroup></TrackGroups>
                      </Sequence>
                      <VideoTrackGroup ObjectID="21"><TrackGroup><Tracks><Track ObjectURef="alternate-video"/></Tracks>
                        <FrameRate>10160640000</FrameRate></TrackGroup><FrameRect>0,0,640,480</FrameRect></VideoTrackGroup>
                      <VideoClipTrack ObjectUID="alternate-video"><ClipTrack><Track/>
                        <ClipItems><TrackItems><TrackItem ObjectRef="22"/></TrackItems></ClipItems>
                      </ClipTrack></VideoClipTrack>
                      <VideoClipTrackItem ObjectID="22"><ClipTrackItem>
                        <TrackItem><Start>508032000000</Start><End>1016064000000</End></TrackItem><SubClip ObjectRef="6"/>
                      </ClipTrackItem></VideoClipTrackItem>
                      <VideoTrackGroup ObjectID="2"><TrackGroup><Tracks><Track ObjectURef="video"/></Tracks>
                        <FrameRate>8475667200</FrameRate></TrackGroup><FrameRect>0,0,640,360</FrameRect></VideoTrackGroup>
                      <AudioTrackGroup ObjectID="3"><TrackGroup><Tracks><Track ObjectURef="audio"/></Tracks>
                        <FrameRate>5292000</FrameRate></TrackGroup></AudioTrackGroup>
                      <VideoClipTrack ObjectUID="video"><ClipTrack><Track/><ClipItems><TrackItems><TrackItem ObjectRef="4"/></TrackItems></ClipItems></ClipTrack></VideoClipTrack>
                      <AudioClipTrack ObjectUID="audio"><ClipTrack><Track/><ClipItems><TrackItems><TrackItem ObjectRef="5"/></TrackItems></ClipItems>
                        <TransitionItems><TrackItems><TrackItem ObjectRef="20"/></TrackItems></TransitionItems></ClipTrack></AudioClipTrack>
                      <VideoClipTrackItem ObjectID="4"><ClipTrackItem><TrackItem><Start>254016000000</Start><End>762048000000</End></TrackItem><SubClip ObjectRef="6"/></ClipTrackItem></VideoClipTrackItem>
                      <AudioClipTrackItem ObjectID="5"><ClipTrackItem><TrackItem><Start>254016000000</Start><End>762048000000</End></TrackItem><SubClip ObjectRef="7"/></ClipTrackItem></AudioClipTrackItem>
                      <SubClip ObjectID="6"><Name>Video</Name><Clip ObjectRef="8"/></SubClip>
                      <SubClip ObjectID="7"><Name>Audio</Name><Clip ObjectRef="9"/></SubClip>
                      <VideoClip ObjectID="8"><Clip><Source ObjectRef="10"/><InPoint>127008000000</InPoint><OutPoint>635040000000</OutPoint></Clip></VideoClip>
                      <AudioClip ObjectID="9"><Clip><Source ObjectRef="10"/><InPoint>127008000000</InPoint><OutPoint>635040000000</OutPoint></Clip>
                        <SecondaryContents><SecondaryContentItem Index="0" ObjectRef="17"/><SecondaryContentItem Index="1" ObjectRef="18"/></SecondaryContents>
                      </AudioClip>
                      <VideoMediaSource ObjectID="10"><MediaSource><Media ObjectURef="media"/></MediaSource></VideoMediaSource>
                      <Media ObjectUID="media"><RelativePath>clip estéreo.mp4</RelativePath><AudioStream ObjectRef="11"/><VideoStream ObjectRef="19"/></Media>
                      <AudioStream ObjectID="11"><AudioChannelLayout>[{},{}]</AudioChannelLayout><FrameRate>5292000</FrameRate><Duration>2540160000000</Duration></AudioStream>
                      <VideoStream ObjectID="19"><FrameRate>8475667200</FrameRate><Duration>2540160000000</Duration></VideoStream>
                      <Link ObjectID="12"><TrackItemGroup><TrackItems><TrackItem ObjectRef="4"/><TrackItem ObjectRef="5"/></TrackItems></TrackItemGroup></Link>
                      <Markers ObjectID="13"><Markers><Marker><Second ObjectRef="14"/></Marker></Markers></Markers>
                      <Marker ObjectID="14"><DVAMarker>{"DVAMarker":{"mName":"Marca real","mStartTime":{"ticks":508032000000}}}</DVAMarker></Marker>
                      <SecondaryContent ObjectID="17"><Content ObjectRef="10"/><ChannelIndex>1</ChannelIndex></SecondaryContent>
                      <SecondaryContent ObjectID="18"><Content ObjectRef="10"/><ChannelIndex>0</ChannelIndex></SecondaryContent>
                      <AudioTransitionTrackItem ObjectID="20"><TransitionTrackItem><TrackItem><Start>508032000000</Start><End>762048000000</End></TrackItem>
                        <MatchName>Constant Gain</MatchName><Alignment>254016000000</Alignment><HasOutgoingClip>true</HasOutgoingClip><HasIncomingClip>false</HasIncomingClip>
                      </TransitionTrackItem></AudioTransitionTrackItem>
                    </PremiereData>
                    """);

            var before = File.ReadAllBytes(file);
            var parsed = PremiereProjectDocument.Read(file);
            Assert.Equal(new[] { "Montaje nativo", "Corte alternativo" }, parsed.SequenceNames);
            Assert.Equal("Corte alternativo", Assert.Single(parsed.ConvertSequences([1]).Project.Sequences).Name);
            var result = parsed.ConvertSequence(0);
            Assert.Empty(result.Warnings);
            var sequence = result.Project.ActiveSequence!;
            Assert.Equal((640, 360), (sequence.Width, sequence.Height));
            Assert.Equal(new Rational(30000, 1001), sequence.Fps);
            Assert.Equal(media, Assert.Single(result.Project.Assets).EffectiveLocator?.Path);
            Assert.All(sequence.Clips, clip =>
            {
                Assert.Equal(Rational.One, clip.TimelineStart);
                Assert.Equal(new Rational(2, 1), clip.Duration);
                Assert.Equal(new Rational(1, 2), clip.SourceIn);
            });
            Assert.Equal(new AudioChannelRouting(1, 0), sequence.Clips.Single(clip => clip.Name == "Audio").AudioChannelRouting);
            Assert.Equal(2, Assert.Single(sequence.LinkGroups).ClipIds.Count);
            var transition = Assert.Single(sequence.AudioTransitions);
            Assert.Equal(AudioTransitionOperations.FadeOut, transition.Kind);
            Assert.Equal(1, transition.DurationSeconds);
            Assert.Equal(new Rational(2, 1), Assert.Single(sequence.Markers).Time);
            var combined = parsed.ConvertSequences([1, 0, 1]);
            Assert.Empty(combined.Warnings);
            Assert.Equal(parsed.SequenceNames, combined.Project.Sequences.Select(item => item.Name));
            Assert.Same(combined.Project.Sequences[0], combined.Project.ActiveSequence);
            var shared = Assert.Single(combined.Project.Assets);
            var alternate = combined.Project.Sequences[1];
            Assert.Equal((640, 480, new Rational(25, 1)), (alternate.Width, alternate.Height, alternate.Fps));
            var secondClip = Assert.Single(alternate.Clips);
            Assert.Equal(new Rational(2, 1), secondClip.TimelineStart);
            Assert.Equal(shared.Id, secondClip.AssetId);
            Assert.Equal(combined.Project.Sequences[0].Clips.First(clip => clip.Name == "Video").StreamId, secondClip.StreamId);
            Assert.Empty(alternate.LinkGroups);
            Assert.Single(combined.Project.Sequences[0].AudioTransitions);
            Assert.Single(combined.Project.Sequences[0].Markers);
            Assert.Equal(before, File.ReadAllBytes(file));
        }
        finally { directory.Delete(recursive: true); }
    }
}

using Prometheus.Core.Model;
using Prometheus.Core.Primitives;
using Prometheus.Core.Storage;

namespace Prometheus.UnitTests;

public sealed class PremiereXmlImportTests
{
    [Fact]
    public void PreservesNtscCutsCrossTrackLinksSequenceMarkersAndRelink()
    {
        var folder = Directory.CreateTempSubdirectory("premiere-xml-");
        try
        {
            var original = Path.Combine(folder.FullName, "Fuente avión #1.mp4");
            var absoluteUri = new Uri(original).AbsoluteUri;
            var uri = OperatingSystem.IsWindows()
                ? "file://localhost/" + absoluteUri["file:///".Length..].Replace(":/", "%3a/")
                : absoluteUri;
            var input = Path.Combine(folder.FullName, "Montaje.xml");
            File.WriteAllText(input, $$"""
                <?xml version="1.0" encoding="UTF-8"?>
                <!DOCTYPE xmeml>
                <xmeml version="4"><project><children>
                  <sequence id="main"><name>Montaje de prueba</name><rate><timebase>30</timebase><ntsc>TRUE</ntsc></rate>
                    <marker><name>Segundo corte</name><in>35</in><out>-1</out></marker>
                    <media><video><format><samplecharacteristics><width>1280</width><height>720</height></samplecharacteristics></format><track>
                      <clipitem id="v1"><name>Video A</name><start>0</start><end>30</end><in>10</in>
                        <file id="source"/><link><linkclipref>a1</linkclipref></link></clipitem>
                      <clipitem id="v2"><name>Video B</name><start>35</start><end>60</end><in>45</in>
                        <file id="source"/><link><mediatype>audio</mediatype><trackindex>1</trackindex><clipindex>2</clipindex></link></clipitem>
                    </track></video><audio><track>
                      <clipitem id="a1"><name>Audio A</name><start>0</start><end>30</end><in>10</in>
                        <file id="source"><name>Fuente avión #1.mp4</name><pathurl>{{uri}}</pathurl><duration>120</duration>
                        <rate><timebase>30</timebase><ntsc>TRUE</ntsc></rate></file></clipitem>
                      <clipitem id="a2"><name>Audio B</name><start>35</start><end>60</end>
                        <pproTicksIn>381405024000</pproTicksIn><file id="source"/></clipitem>
                    </track></audio></media>
                  </sequence>
                </children></project></xmeml>
                """);
            var parsed = PremiereXmlDocument.Read(input);
            Assert.Equal("Montaje de prueba", Assert.Single(parsed.SequenceNames));
            var result = parsed.ConvertSequence(0);
            var project = result.Project;
            var seq = project.ActiveSequence!;
            Assert.Empty(result.Warnings);
            Assert.Equal(new Rational(30000, 1001), seq.Fps);
            Assert.Equal((1280, 720), (seq.Width, seq.Height));
            Assert.Equal(new Rational(35 * 1001, 30000), Assert.Single(seq.Markers).Time);
            var a = seq.Clips.Single(c => c.Name == "Video A");
            var b = seq.Clips.Single(c => c.Name == "Video B");
            Assert.Equal(new Rational(35035, 30000), b.TimelineStart);
            Assert.Equal(new Rational(1001, 2000), b.SourceIn - a.SourceIn - new Rational(20020, 30000));
            Assert.Equal(b.SourceIn, seq.Clips.Single(c => c.Name == "Audio B").SourceIn);
            Assert.Equal(2, seq.LinkGroups.Count);
            Assert.All(seq.LinkGroups, group => Assert.Equal(2, group.ClipIds.Count));
            var asset = Assert.Single(project.Assets);
            Assert.Equal(original, asset.EffectiveLocator?.Path);

            var replacement = Path.Combine(folder.FullName, "Medio reenlazado.mp4");
            File.WriteAllBytes(replacement, [1]);
            var saved = Path.Combine(folder.FullName, "Importado.pthproj");
            Assert.True(ProjectMediaRecovery.NeedsRecovery(asset, saved));
            var candidate = Assert.Single(ProjectStore.Clone(project).Assets);
            ProjectMediaRecovery.Relink(project, asset, replacement, candidate);
            ProjectStore.SaveTransactional(project, saved);
            var reopened = ProjectStore.LoadTransactional(saved, out _);
            Assert.Equal(replacement, Assert.Single(reopened.Assets).EffectiveLocator?.Path);
            Assert.Equal(2, reopened.ActiveSequence!.LinkGroups.Count);
            Assert.Equal(b.TimelineStart, reopened.ActiveSequence.Clips.Single(c => c.Id == b.Id).TimelineStart);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(0, 1, 2)]
    [InlineData(5, 2, 3)]
    public void GroupsOnlyMatchingExplodedStereoClips(int rightStart, int audioTracks, int groupSize)
    {
        var input = Path.GetTempFileName();
        try
        {
            File.WriteAllText(input, $$"""
                <xmeml version="4"><sequence><rate><timebase>60</timebase></rate><media>
                    <video><track><clipitem id="v"><start>0</start><end>60</end><file id="media">
                        <pathurl>stereo.mp4</pathurl><media><audio><channelcount>2</channelcount></audio></media>
                    </file><link><linkclipref>l</linkclipref></link><link><linkclipref>r</linkclipref></link>
                    </clipitem></track></video>
                    <audio>
                        <track premiereTrackType="Stereo" totalExplodedTrackCount="2" currentExplodedTrackIndex="0">
                            <outputchannelindex>1</outputchannelindex>
                            <clipitem id="l"><start>0</start><end>60</end><file id="media"/>
                                <sourcetrack><trackindex>2</trackindex></sourcetrack>
                                <filter><effect><effectid>audiolevels</effectid>
                                  <parameter><parameterid>level</parameterid><value>1</value></parameter>
                                </effect></filter></clipitem></track>
                        <track premiereTrackType="Stereo" totalExplodedTrackCount="2" currentExplodedTrackIndex="1">
                            <outputchannelindex>2</outputchannelindex>
                            <clipitem id="r"><start>{{rightStart}}</start><end>60</end><file id="media"/>
                                <sourcetrack><trackindex>1</trackindex></sourcetrack></clipitem></track>
                    </audio>
                </media></sequence></xmeml>
                """);
            var result = PremiereXmlDocument.Read(input).ConvertSequence(0);
            Assert.Empty(result.Warnings);
            var seq = ProjectStore.Clone(result.Project).ActiveSequence!;
            var tracks = seq.Tracks.Where(track => track.Kind == "audio").ToArray();
            Assert.Equal(audioTracks, tracks.Length);
            var group = Assert.Single(seq.LinkGroups);
            Assert.Equal(groupSize, group.ClipIds.Count);
            Assert.All(group.ClipIds, id => Assert.Contains(seq.Clips, clip => clip.Id == id));
            Assert.Equal(new AudioChannelRouting(1, audioTracks == 1 ? 0 : null),
                Assert.Single(seq.Clips.Where(clip => clip.TrackId == tracks[0].Id)).AudioChannelRouting);
            if (audioTracks == 2)
                Assert.Equal(new AudioChannelRouting(null, 0),
                    Assert.Single(seq.Clips.Where(clip => clip.TrackId == tracks[1].Id)).AudioChannelRouting);
        }
        finally { File.Delete(input); }
    }

    [Fact]
    public void TransitionSentinelsResolveToCleanCutWithSourceTrim()
    {
        var input = Path.GetTempFileName();
        try
        {
            File.WriteAllText(input, """
                <xmeml version="5"><sequence><rate><timebase>25</timebase></rate><media><video><track>
                    <clipitem><name>Salida</name><start>0</start><end>-1</end><in>0</in><file><pathurl>a.mp4</pathurl></file></clipitem>
                    <transitionitem><start>18</start><end>24</end><alignment>center</alignment><cutPointTicks>223534080000</cutPointTicks></transitionitem>
                    <clipitem><name>Entrada</name><start>-1</start><end>45</end><in>5</in><file><pathurl>b.mp4</pathurl></file></clipitem>
                </track></video></media></sequence></xmeml>
                """);
            var result = PremiereXmlDocument.Read(input).ConvertSequence(0);
            var sequence = result.Project.ActiveSequence!;
            Assert.Equal(new Rational(22, 25), sequence.Clips[0].Duration);
            Assert.Equal(new Rational(22, 25), sequence.Clips[1].TimelineStart);
            Assert.Equal(new Rational(9, 25), sequence.Clips[1].SourceIn);
            Assert.Empty(sequence.VideoTransitions);
            Assert.Contains("Las transiciones se importaron como cortes.", result.Warnings);
        }
        finally { File.Delete(input); }
    }
}

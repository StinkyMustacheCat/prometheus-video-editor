using Prometheus.Core.Model;
using Prometheus.Core.Primitives;
using Prometheus.Core.Storage;
using Prometheus.Core.Timeline;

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

    [Fact]
    public void SelectedXmlSequencesSaveAsSeparateMontagesSharingTheirSource()
    {
        var folder = Directory.CreateTempSubdirectory("premiere-xml-multiple-");
        try
        {
            var input = Path.Combine(folder.FullName, "Varias.xml");
            File.WriteAllText(input, """
                <xmeml version="4"><project><children>
                  <sequence><name>Corte</name><rate><timebase>25</timebase></rate><media><video><track>
                    <clipitem><start>0</start><end>25</end><file id="source"><pathurl>video.mp4</pathurl></file></clipitem>
                  </track></video></media></sequence>
                  <sequence><name>Omitir</name><media/></sequence>
                  <sequence><name>Corte</name><rate><timebase>60</timebase></rate><media><video><track>
                    <clipitem><start>120</start><end>180</end><file id="source"/></clipitem>
                  </track></video></media><marker><name>Entrada</name><in>120</in></marker></sequence>
                </children></project></xmeml>
                """);
            var document = PremiereXmlDocument.Read(input);
            Assert.Equal(new[] { "Corte", "Omitir", "Corte" }, document.SequenceNames);
            Assert.Throws<ArgumentOutOfRangeException>(() => document.ConvertSequences([]));
            Assert.Contains("Omitir", Assert.Throws<InvalidDataException>(() => document.ConvertSequences([0, 1])).Message);

            var imported = document.ConvertSequences([0, 2]);
            Assert.Empty(imported.Warnings);
            var file = Path.Combine(folder.FullName, "Importado.pthproj");
            ProjectStore.SaveTransactional(imported.Project, file);
            var reopened = ProjectStore.LoadTransactional(file, out _);
            Assert.Equal(new[] { "Corte", "Corte 2" }, reopened.Sequences.Select(sequence => sequence.Name));
            Assert.Same(reopened.Sequences[0], reopened.ActiveSequence);
            var media = Assert.Single(reopened.Assets);
            Assert.All(reopened.Sequences, sequence => Assert.Equal(media.Id, Assert.Single(sequence.Clips).AssetId));
            Assert.NotEqual(reopened.Sequences[0].Clips[0].Id, reopened.Sequences[1].Clips[0].Id);
            Assert.Equal(new Rational(25, 1), reopened.Sequences[0].Fps);
            Assert.Equal(new Rational(60, 1), reopened.Sequences[1].Fps);
            Assert.Equal(new Rational(2, 1), Assert.Single(reopened.Sequences[1].Markers).Time);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void AnEmbeddedSequenceCreatesIndependentEditableInstancesAndAnOptionalMontage()
    {
        var input = Path.GetTempFileName();
        try
        {
            File.WriteAllText(input, """
                <xmeml version="4"><sequence id="parent"><name>Padre</name><rate><timebase>25</timebase></rate>
                  <media><video><track>
                    <clipitem><name>Primera</name><start>0</start><end>50</end><in>0</in>
                      <sequence id="child"><name>Interior</name><rate><timebase>25</timebase></rate>
                        <media><video><track>
                          <clipitem><name>Origen</name><start>0</start><end>100</end><file><pathurl>video.mp4</pathurl></file></clipitem>
                        </track></video></media>
                      </sequence>
                    </clipitem>
                    <clipitem><name>Segunda</name><start>200</start><end>250</end><in>25</in><sequence id="child"/></clipitem>
                  </track></video></media>
                </sequence></xmeml>
                """);
            var document = PremiereXmlDocument.Read(input);
            Assert.Equal(new[] { "Padre", "Interior" }, document.SequenceNames);
            Assert.Equal("Padre", Assert.Single(document.ImportChoices[1].UsedBy));
            Assert.Single(document.ConvertSequences([0]).Project.Sequences);
            var result = document.ConvertSequences([0, 1]);
            Assert.Empty(result.Warnings);
            var project = result.Project;
            var parent = project.ActiveSequence!;
            var original = project.Sequences[1];
            var outer = parent.Clips.OrderBy(clip => clip.TimelineStart).ToArray();
            Assert.Equal(Rational.Zero, outer[0].SourceIn);
            Assert.Equal(Rational.One, outer[1].SourceIn);
            Assert.NotEqual(outer[0].AssetId, outer[1].AssetId);
            Assert.Single(project.Assets, asset => asset.Source.Kind == "local");
            var first = Assert.Single(outer[0].NestedContent!.Clips);
            var second = Assert.Single(outer[1].NestedContent!.Clips);
            Assert.NotEqual(first.Id, second.Id);
            Assert.Equal(first.AssetId, second.AssetId);
            NestedMediaOperations.SetChildProperties(project, outer[0].Id, first.Id, "Solo la primera", true, 0, 0);
            Assert.Equal("Solo la primera", first.Name);
            Assert.Equal("Origen", second.Name);
            Assert.Equal("Origen", Assert.Single(original.Clips).Name);
            Assert.Equal(second.Id, Assert.Single(NestedRenderPlan.At(project, 8.5, "video")).Clip.Id);
        }
        finally { File.Delete(input); }
    }

    [Fact]
    public void CircularNestedReferenceCannotExpandIndefinitely()
    {
        var input = Path.GetTempFileName();
        try
        {
            File.WriteAllText(input, """
                <xmeml version="4"><sequence id="parent"><name>Ciclo</name><rate><timebase>25</timebase></rate>
                  <media><video><track>
                    <clipitem><start>0</start><end>25</end><sequence id="parent"/></clipitem>
                  </track></video></media>
                </sequence></xmeml>
                """);
            var document = PremiereXmlDocument.Read(input);
            Assert.Contains("referencia circular", Assert.Throws<InvalidDataException>(() => document.ConvertSequence(0)).Message);
        }
        finally { File.Delete(input); }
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
    public void AdobeStereoPlacementCanUseTheSameMonoSourceForBothOutputs()
    {
        var input = Path.GetTempFileName();
        try
        {
            File.WriteAllText(input, """
                <xmeml version="4"><sequence MZ.Sequence.EditingModeGUID="mode">
                  <rate><timebase>30</timebase></rate><media><audio>
                    <track premiereTrackType="Stereo" totalExplodedTrackCount="2" currentExplodedTrackIndex="0">
                      <clipitem id="l" premiereChannelType="stereo"><start>0</start><end>30</end>
                        <file id="f"><pathurl>mono.wav</pathurl><media><audio><channelcount>1</channelcount></audio></media></file>
                        <sourcetrack><trackindex>1</trackindex></sourcetrack><link><linkclipref>r</linkclipref></link>
                      </clipitem>
                    </track>
                    <track premiereTrackType="Stereo" totalExplodedTrackCount="2" currentExplodedTrackIndex="1">
                      <clipitem id="r" premiereChannelType="stereo"><start>0</start><end>30</end><file id="f"/>
                        <sourcetrack><trackindex>2</trackindex></sourcetrack><link><linkclipref>l</linkclipref></link>
                      </clipitem>
                    </track>
                  </audio></media>
                </sequence></xmeml>
                """);
            var result = PremiereXmlDocument.Read(input).ConvertSequence(0);
            Assert.Empty(result.Warnings);
            var clip = Assert.Single(result.Project.ActiveSequence!.Clips);
            Assert.Equal(new AudioChannelRouting(0, 0), clip.AudioChannelRouting);
            Assert.Equal(1, Assert.Single(Assert.Single(result.Project.Assets).Streams).Channels);
        }
        finally { File.Delete(input); }
    }

    [Fact]
    public void AdobePositionKeysUseTheAnchorAndStaticOpacityStaysFixed()
    {
        var input = Path.GetTempFileName();
        try
        {
            File.WriteAllText(input, """
                <xmeml version="4"><sequence MZ.Sequence.EditingModeGUID="mode">
                  <rate><timebase>30</timebase><ntsc>TRUE</ntsc></rate>
                  <media><video>
                    <format><samplecharacteristics><width>1280</width><height>720</height></samplecharacteristics></format>
                    <track><clipitem><start>0</start><end>90</end><in>15</in>
                      <rate><timebase>30</timebase><ntsc>TRUE</ntsc></rate>
                      <file><pathurl>video.mp4</pathurl><rate><timebase>60</timebase></rate>
                        <media><video><samplecharacteristics><width>1920</width><height>1080</height></samplecharacteristics></video></media>
                      </file>
                      <filter><effect><effectid>basic</effectid>
                        <parameter authoringApp="PremierePro"><parameterid>center</parameterid>
                          <value><horiz>0.1</horiz><vert>-0.05</vert></value>
                          <keyframe><when>15</when><value><horiz>0</horiz><vert>0.02</vert></value></keyframe>
                          <keyframe><when>45</when><value><horiz>0.11</horiz><vert>0.2</vert></value></keyframe>
                        </parameter>
                        <parameter><parameterid>centerOffset</parameterid>
                          <value><horiz>0.1</horiz><vert>-0.07</vert></value>
                        </parameter>
                      </effect></filter>
                      <filter><effect><effectid>opacity</effectid>
                        <parameter><parameterid>opacity</parameterid><value>79</value>
                          <keyframe><when>0</when><value>79</value></keyframe>
                        </parameter>
                      </effect></filter>
                    </clipitem></track>
                  </video></media>
                </sequence></xmeml>
                """);
            var result = PremiereXmlDocument.Read(input).ConvertSequence(0);
            var clip = Assert.Single(result.Project.ActiveSequence!.Clips);
            Assert.Single(result.Warnings, warning => warning.Contains("manijas Bézier"));
            Assert.Equal(.6, clip.Visual.AnchorX, 6);
            Assert.Equal(.43, clip.Visual.AnchorY, 6);
            Assert.Equal(.79, clip.Visual.Opacity, 6);
            Assert.Equal(.15, KeyframeAnimation.Evaluate(clip, "visual.position_x", 0, 0), 6);
            Assert.Equal(-.075, KeyframeAnimation.Evaluate(clip, "visual.position_y", 0, 0), 6);
            Assert.Equal(.315, KeyframeAnimation.Evaluate(clip, "visual.position_x", 1.001, 0), 6);
            Assert.Equal(.195, KeyframeAnimation.Evaluate(clip, "visual.position_y", 1.001, 0), 6);
            Assert.Equal(2, clip.KeyframeTracks.Count);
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

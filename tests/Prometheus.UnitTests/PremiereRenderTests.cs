using Prometheus.Client.Services;
using Prometheus.Core.Model;
using Prometheus.Core.Primitives;
using Prometheus.Core.Storage;
using Prometheus.Core.Timeline;

namespace Prometheus.UnitTests;

public sealed class PremiereRenderTests
{
    [Fact]
    public async Task RenderedNestedPlacementsShareOneMovForLinkedStreamsAndKeepStandaloneAudio()
    {
        var directory = Directory.CreateTempSubdirectory("premiere-render-nest-");
        try
        {
            var project = ProjectStore.CreateNew();
            var sequence = project.ActiveSequence!;
            var source = Path.Combine(directory.FullName, "Fuente.mp4");
            File.WriteAllBytes(source, [1]);
            var streams = new List<StreamInfo>
            {
                new() { Id = "v", Kind = "video", Duration = Rational.Time(8) },
                new() { Id = "a", Kind = "audio", Channels = 2, Duration = Rational.Time(8) }
            };
            project.Assets.Add(new Asset { Id = "source", Name = "Fuente", Streams = streams, Source = new MediaSource { Uri = source } });
            foreach (var stream in streams)
                sequence.Clips.Add(new Clip { AssetId = "source", StreamId = stream.Id,
                    TrackId = sequence.Tracks.First(track => track.Kind == stream.Kind).Id,
                    TimelineStart = Rational.Time(2), Duration = Rational.Time(4) });
            var outerId = NestedMediaOperations.Create(project, sequence.Clips.Select(clip => clip.Id).ToArray());
            foreach (var clip in sequence.Clips)
            {
                clip.SourceIn = Rational.Time(.5);
                clip.Duration = Rational.Time(2);
            }
            sequence.Clips.Single(clip => clip.Id == outerId).Enabled = false;
            var standalone = ProjectStore.Clone(project).ActiveSequence!.Clips.Single(clip => clip.NestedRole == "audio");
            standalone.Id = Guid.NewGuid().ToString("N");
            standalone.TimelineStart = Rational.Time(6);
            sequence.Clips.Add(standalone);
            var prepared = ProjectStore.Clone(project);
            var xml = Path.Combine(directory.FullName, "Salida.xml");
            var formats = new List<ExportFormat>();
            await PremiereRenderService.PrepareAsync(prepared, xml, new(false, false, Nested: true), null, default,
                (isolated, path, format, _) =>
                {
                    var active = isolated.ActiveSequence!;
                    Assert.Equal(format == ExportFormat.Wav ? 1 : 2, active.Clips.Count);
                    Assert.All(active.Clips, placement =>
                    {
                        Assert.NotNull(placement.NestedContent);
                        Assert.True(placement.Enabled);
                        Assert.Equal(Rational.Time(.5), placement.SourceIn);
                    });
                    Assert.Equal(format == ExportFormat.Wav ? (6d, 8d) : (2d, 4d),
                        (active.MarkInSeconds!.Value, active.MarkOutSeconds!.Value));
                    formats.Add(format);
                    File.WriteAllBytes(path, [1]);
                    return Task.CompletedTask;
                });
            Assert.Equal(new[] { ExportFormat.ProRes4444, ExportFormat.Wav }, formats);
            Assert.All(sequence.Clips, clip => Assert.NotNull(clip.NestedContent));
            var export = PremiereXmlExport.Create(prepared, null);
            Assert.Empty(export.Warnings);
            Assert.Single(export.Document.Descendants("sequence"));
            export.Document.Save(xml);
            var restored = PremiereXmlDocument.Read(xml).ConvertSequence(0);
            var montage = restored.Project.ActiveSequence!;
            Assert.Equal(3, montage.Clips.Count);
            var linked = Assert.Single(montage.LinkGroups).ClipIds.Select(id => montage.Clips.Single(clip => clip.Id == id)).ToArray();
            Assert.Equal(2, linked.Length);
            Assert.Equal(linked[0].AssetId, linked[1].AssetId);
            Assert.All(linked, clip => Assert.Equal(Rational.Time(2), clip.TimelineStart));
            Assert.Equal(Rational.Time(6), Assert.Single(montage.Clips, clip => !linked.Contains(clip)).TimelineStart);
            Assert.All(montage.Clips, clip =>
            {
                Assert.Null(clip.NestedContent);
                Assert.Equal(Rational.Zero, clip.SourceIn);
                Assert.Equal(Rational.Time(2), clip.Duration);
            });
            Assert.Single(montage.Clips, clip => !clip.Enabled);
            var mov = Assert.Single(restored.Project.Assets, asset => asset.EffectiveLocator!.Path.EndsWith(".mov"));
            Assert.Equal(2, mov.Streams.Count);
            Assert.Single(restored.Project.Assets, asset => asset.EffectiveLocator!.Path.EndsWith(".wav"));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task ExchangeBakesMgtAndTransitionRangesAndLeavesAdjacentAudioEditable()
    {
        var folder = Directory.CreateTempSubdirectory("premiere-render-");
        try
        {
            var original = ProjectStore.CreateNew("Montaje");
            var sequence = original.ActiveSequence!;
            var video = sequence.Tracks.First(track => track.Kind == "video");
            var titleTrack = CollisionEngine.AddTrack(sequence, "video");
            var audio = sequence.Tracks.First(track => track.Kind == "audio");
            Clip Place(Track lane, double start, double duration, string name, bool mgt = false)
            {
                var stream = new StreamInfo { Id = Guid.NewGuid().ToString("N"), Kind = lane.Kind, Duration = Rational.Time(20), Channels = lane.Kind == "audio" ? 2 : null };
                var path = Path.Combine(folder.FullName, name + ".mp4");
                File.WriteAllBytes(path, [1]);
                var asset = new Asset { Id = Guid.NewGuid().ToString("N"), Name = name, Streams = [stream],
                    Source = new MediaSource { Kind = mgt ? "mgt" : "local", Uri = path } };
                original.Assets.Add(asset);
                var clip = new Clip { AssetId = asset.Id, StreamId = stream.Id, TrackId = lane.Id, Name = name,
                    TimelineStart = Rational.Time(start), Duration = Rational.Time(duration) };
                sequence.Clips.Add(clip);
                return clip;
            }
            var first = Place(video, 0, 2, "Inicio");
            var second = Place(video, 2, 2, "Final");
            var title = Place(titleTrack, 1, 2, "Título", mgt: true);
            var music = Place(audio, 0, 4, "Música");
            sequence.VideoTransitions.Add(new VideoTransition { LeftClipId = first.Id, RightClipId = second.Id,
                Kind = VideoTransitionOperations.DipBlack, DurationFrames = 30 });
            sequence.AudioTransitions.Add(new AudioTransition { ClipId = music.Id, Kind = AudioTransitionOperations.FadeOut, DurationSeconds = .5 });
            sequence.LinkGroups.Add(new LinkGroup { ClipIds = [first.Id, music.Id] });
            SubtitleTrack.Add(original, "Texto de intercambio", 2, 1);
            var copy = ProjectStore.Clone(original);
            var xml = Path.Combine(folder.FullName, "Montaje.xml");
            var rendered = new List<(ExportFormat Format, double? Start, double? End)>();
            await PremiereRenderService.PrepareAsync(copy, xml, new(true, true), null, default,
                (project, path, format, _) =>
                {
                    var active = project.ActiveSequence!;
                    Assert.Null(SubtitleTrack.Find(active));
                    rendered.Add((format, active.MarkInSeconds, active.MarkOutSeconds));
                    File.WriteAllBytes(path, [1]);
                    return Task.CompletedTask;
                });
            Assert.Equal(new[] { ExportFormat.ProRes4444, ExportFormat.ProRes422, ExportFormat.Wav }, rendered.Select(item => item.Format));
            Assert.Equal((1d, 3d), (rendered[0].Start!.Value, rendered[0].End!.Value));
            Assert.Equal((3.5d, 4d), (rendered[2].Start!.Value, rendered[2].End!.Value));

            var prepared = copy.ActiveSequence!;
            Assert.Equal(Rational.Time(4), music.Duration);
            Assert.Single(sequence.VideoTransitions);
            Assert.Empty(prepared.VideoTransitions);
            Assert.Empty(prepared.AudioTransitions);
            Assert.Equal(Rational.Time(3.5), prepared.Clips.Single(clip => clip.Id == music.Id).Duration);
            var localTitle = prepared.Clips.Single(clip => clip.Id == title.Id);
            Assert.EndsWith(".mov", copy.Assets.Single(asset => asset.Id == localTitle.AssetId).EffectiveLocator?.Path);
            Assert.Contains(music.Id, Assert.Single(prepared.LinkGroups).ClipIds);
            var exported = PremiereXmlExport.Create(copy, null);
            Assert.NotNull(exported.Subtitles);
            exported.Document.Save(xml);
            var reimported = PremiereXmlDocument.Read(xml).ConvertSequence(0);
            Assert.Contains(reimported.Project.Assets, asset => asset.EffectiveLocator?.Path.EndsWith(".wav") == true);
            Assert.Equal(2, reimported.Project.Assets.Count(asset => asset.EffectiveLocator?.Path.EndsWith(".mov") == true));
        }
        finally { folder.Delete(recursive: true); }
    }
}

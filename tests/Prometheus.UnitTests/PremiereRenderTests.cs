using Prometheus.Client.Services;
using Prometheus.Core.Model;
using Prometheus.Core.Primitives;
using Prometheus.Core.Storage;
using Prometheus.Core.Timeline;

namespace Prometheus.UnitTests;

public sealed class PremiereRenderTests
{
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

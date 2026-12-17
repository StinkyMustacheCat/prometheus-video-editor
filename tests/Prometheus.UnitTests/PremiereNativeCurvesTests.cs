using Prometheus.Core.Model;
using Prometheus.Core.Primitives;
using Prometheus.Core.Storage;
using Prometheus.Core.Timeline;

namespace Prometheus.UnitTests;

public sealed class PremiereNativeCurvesTests
{
    [Theory]
    [InlineData(1, 2, false)]
    [InlineData(5, 4, true)]
    [InlineData(2, 1, false)]
    public void PreservesNativeSpeedTrimsAndEditableCurvesInsideCapsules(int numerator, int denominator, bool independentPosition)
    {
        var directory = Directory.CreateTempSubdirectory("premiere-native-curves-");
        try
        {
            var source = Path.Combine(directory.FullName, "Medio.mp4");
            File.WriteAllBytes(source, [1]);
            var project = ProjectStore.CreateNew("Curvas");
            var main = project.ActiveSequence!;
            main.Name = "Principal";
            main.Width = 640;
            main.Height = 360;
            main.Fps = new Rational(30, 1);
            var streams = new[] { new StreamInfo { Id = "image", Kind = "video", NominalFps = main.Fps,
                    Width = 640, Height = 360, Duration = Rational.Time(12) },
                new StreamInfo { Id = "audio", Kind = "audio", Channels = 2, SampleRate = 48000, Duration = Rational.Time(12) } };
            project.Assets.Add(new Asset { Id = "media", Source = new MediaSource { Uri = source }, Streams = [.. streams] });
            var pair = streams.Select(stream => new Clip { AssetId = "media", StreamId = stream.Id, Name = "Retimado",
                TrackId = main.Tracks.First(track => track.Kind == stream.Kind).Id, TimelineStart = Rational.Time(3),
                SourceIn = new Rational(181, 30), Duration = Rational.Time(2), Speed = new Rational(numerator, denominator) }).ToArray();
            main.Clips.AddRange(pair);
            main.LinkGroups.Add(new LinkGroup { ClipIds = [pair[0].Id, pair[1].Id] });
            Curve("visual.rotation", 0, 40, .65);
            Curve("visual.opacity", 1, .35, .65);
            Curve("visual.scale_x", 1, .6, .65);
            Curve("visual.scale_y", 1, .6, .65);
            Curve("visual.position_x", 0, .125, .65);
            Curve("visual.position_y", 0, .12, independentPosition ? .4 : .65);
            NestedMediaOperations.Create(project, pair.Select(clip => clip.Id), "Cápsula");
            SequenceOperations.Create(project, "Alterno");

            var destination = Path.Combine(directory.FullName, "Curvas.prproj");
            var warnings = PremiereProjectExport.Write(project, null, destination, [0, 1]);
            if (independentPosition)
                Assert.Contains("Posición", Assert.Single(warnings));
            else
                Assert.Empty(warnings);

            var document = PremiereProjectDocument.Read(destination);
            Assert.Equal(3, document.ImportChoices.Count);
            var restored = document.ConvertSequences([0, 1]).Project;
            Assert.Equal(["Principal", "Alterno"], restored.Sequences.Select(s => s.Name));
            var picture = restored.Sequences[0].Clips.Single(clip => clip.NestedRole == "video");
            var body = Assert.IsType<NestedContent>(picture.NestedContent);
            Assert.Equal(2, Assert.Single(body.LinkGroups).ClipIds.Count);
            Assert.All(body.Clips, clip =>
            {
                Assert.Equal(new Rational(181, 30), clip.SourceIn);
                Assert.Equal(new Rational(numerator, denominator), clip.Speed);
                Assert.Equal(Rational.Time(2), clip.Duration);
            });
            var recovered = body.Clips.Single(clip => clip.KeyframeTracks.Count > 0);
            foreach (var track in recovered.KeyframeTracks)
            {
                var sampled = independentPosition && track.Target.StartsWith("visual.position_", StringComparison.Ordinal);
                Assert.Equal(sampled ? 46 : 2, track.Points.Count);
                Assert.Equal(sampled ? "linear" : "bezier", track.Points[0].Interpolation);
                if (!sampled) Assert.Equal(.65, track.Points[0].BezierX1, 8);
                for (var frame = 0; frame <= 45; frame++)
                {
                    var offset = frame / 30d;
                    Assert.Equal(KeyframeAnimation.Evaluate(pair[0], track.Target, pair[0].TimelineStart.Seconds + offset, 0),
                        KeyframeAnimation.Evaluate(recovered, track.Target, recovered.TimelineStart.Seconds + offset, 0), 5);
                }
            }

            void Curve(string target, double start, double end, double x1)
            {
                KeyframeAnimation.Set(pair[0], target, 3, start);
                KeyframeAnimation.Set(pair[0], target, 4.5, end);
                Assert.True(KeyframeAnimation.SetBezier(pair[0], target, 3, x1, .02, .78, .2));
            }
        }
        finally { directory.Delete(recursive: true); }
    }
}

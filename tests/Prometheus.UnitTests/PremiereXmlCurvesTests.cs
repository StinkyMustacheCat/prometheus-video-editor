using System.Xml.Linq;
using Prometheus.Core.Model;
using Prometheus.Core.Primitives;
using Prometheus.Core.Storage;

namespace Prometheus.UnitTests;

public sealed class PremiereXmlCurvesTests
{
    [Theory]
    [InlineData(1, 1)]
    [InlineData(1, 2)]
    public void SamplesTheCurveOnOutputFramesAndPreservesItsOriginalHandles(int speedNumerator, int speedDenominator)
    {
        var folder = Directory.CreateTempSubdirectory("premiere-curves-");
        try
        {
            var project = ProjectStore.CreateNew("Curvas");
            var sequence = project.ActiveSequence!;
            sequence.Fps = new Rational(30, 1);
            var path = Path.Combine(folder.FullName, "Fuente.mp4");
            File.WriteAllBytes(path, [1]);
            project.Assets.Add(new Asset { Id = "video", Name = "Fuente", Source = new MediaSource { Uri = path },
                Streams = [new StreamInfo { Id = "picture", Kind = "video", Width = sequence.Width,
                    Height = sequence.Height, NominalFps = sequence.Fps, Duration = Rational.Time(12) }] });
            var clip = new Clip { Name = "Curva", AssetId = "video", StreamId = "picture",
                TrackId = sequence.Tracks.First(track => track.Kind == "video").Id, TimelineStart = Rational.Time(3),
                SourceIn = Rational.Time(2), Duration = Rational.Time(2), Speed = new Rational(speedNumerator, speedDenominator) };
            sequence.Clips.Add(clip);
            Set("visual.position_x", 0, .2);
            Set("visual.position_y", 0, -.1);
            Set("visual.scale_x", 1, .6);
            Set("visual.scale_y", 1, .6);
            Set("visual.rotation", 0, 45);
            Set("visual.opacity", 1, .3);

            var output = PremiereXmlExport.Create(project, null);
            Assert.Equal(4, output.Warnings.Count);
            var xml = Path.Combine(folder.FullName, "Intercambio.xml");
            output.Document.Save(xml);
            var original = Reimport();
            Assert.Equal(6, original.KeyframeTracks.Count);
            Assert.All(original.KeyframeTracks, track =>
            {
                Assert.Equal(2, track.Points.Count);
                Assert.Equal("bezier", track.Points[0].Interpolation);
                Assert.Equal(.75, track.Points[0].BezierX1);
            });

            // The target editor can remove the private extension, or modify a visible value while leaving it behind.
            var rotation = output.Document.Descendants("parameter").Single(parameter => parameter.Element("parameterid")?.Value == "rotation");
            var opacity = output.Document.Descendants("parameter").Single(parameter => parameter.Element("parameterid")?.Value == "opacity");
            var position = output.Document.Descendants("parameter").Single(parameter => parameter.Element("parameterid")?.Value == "center");
            if (clip.Speed == new Rational(1, 2))
                Assert.Equal(Enumerable.Range(60, 16), position.Elements("keyframe").Select(key => (int)key.Element("when")!));
            rotation.Elements("appspecificdata").Remove();
            opacity.Elements("keyframe").ElementAt(15).SetElementValue("value", 60);
            output.Document.Save(xml);
            var edited = Reimport();
            Assert.Equal(clip.Speed, edited.Speed);
            var restoredRotation = KeyframeAnimation.Find(edited, "visual.rotation");
            Assert.NotNull(restoredRotation);
            Assert.Equal(31, restoredRotation.Points.Count);
            Assert.All(restoredRotation.Points, key => Assert.Equal("linear", key.Interpolation));
            for (var frame = 0; frame <= 30; frame++)
            {
                var time = 3 + frame / 30d;
                Assert.Equal(KeyframeAnimation.Evaluate(clip, "visual.rotation", time, 0),
                    KeyframeAnimation.Evaluate(edited, "visual.rotation", time, 0), 5);
            }
            Assert.Equal(.6, KeyframeAnimation.Evaluate(edited, "visual.opacity", 3.5, 1), 6);
            Assert.Equal("bezier", KeyframeAnimation.Find(edited, "visual.position_x")!.Points[0].Interpolation);

            if (clip.Speed == new Rational(1, 2))
            {
                output.Document.Root!.Element("sequence")!.SetAttributeValue("MZ.Sequence.EditingModeGUID", "premiere");
                foreach (var key in rotation.Elements("keyframe"))
                {
                    var when = (int)key.Element("when")!;
                    key.SetElementValue("when", when - when % 2);
                }
                output.Document.Save(xml);
                var adobe = Reimport();
                var recovered = KeyframeAnimation.Find(adobe, "visual.rotation")!;
                Assert.Equal(restoredRotation.Points.Select(point => (point.TimeSeconds, point.Value)),
                    recovered.Points.Select(point => (point.TimeSeconds, point.Value)));
            }

            void Set(string target, double from, double to)
            {
                KeyframeAnimation.Set(clip, target, 3, from);
                KeyframeAnimation.Set(clip, target, 4, to);
                Assert.True(KeyframeAnimation.SetBezier(clip, target, 3, .75, 0, .85, .15));
            }

            Clip Reimport() => Assert.Single(PremiereXmlDocument.Read(xml).ConvertSequence(0).Project.ActiveSequence!.Clips);
        }
        finally { folder.Delete(recursive: true); }
    }
}

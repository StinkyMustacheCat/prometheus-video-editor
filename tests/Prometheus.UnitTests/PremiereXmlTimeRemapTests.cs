using System.Xml.Linq;
using Prometheus.Core.Model;
using Prometheus.Core.Primitives;
using Prometheus.Core.Storage;

namespace Prometheus.UnitTests;

public sealed class PremiereXmlTimeRemapTests
{
    [Theory]
    [InlineData(1, 2)]
    [InlineData(5, 4)]
    [InlineData(2, 1)]
    public void ConstantSpeedKeepsTheSourceRangeAndLinkedStereo(int numerator, int denominator)
    {
        var folder = Directory.CreateTempSubdirectory("premiere-speed-");
        try
        {
            var project = ProjectStore.CreateNew("Velocidad");
            var montage = project.ActiveSequence!;
            montage.Fps = new Rational(30, 1);
            var media = Path.Combine(folder.FullName, "Estéreo.mp4");
            File.WriteAllBytes(media, [1]);
            var asset = new Asset { Id = "source", Name = "Estéreo", Source = new MediaSource { Uri = media },
                Streams =
                [
                    new StreamInfo { Id = "v", Kind = "video", NominalFps = montage.Fps, Duration = Rational.Time(12) },
                    new StreamInfo { Id = "a", Kind = "audio", Channels = 2, Duration = Rational.Time(12) }
                ] };
            project.Assets.Add(asset);
            var speed = new Rational(numerator, denominator);
            var sourceIn = new Rational(121, 30);
            var duration = Rational.One / speed;
            foreach (var stream in asset.Streams)
                montage.Clips.Add(new Clip { Name = "Toma", TrackId = montage.Tracks.First(t => t.Kind == stream.Kind).Id,
                    AssetId = asset.Id, StreamId = stream.Id, TimelineStart = Rational.Time(4),
                    SourceIn = sourceIn, Duration = duration, Speed = speed });
            montage.LinkGroups.Add(new LinkGroup { ClipIds = montage.Clips.Select(clip => clip.Id).ToList() });
            KeyframeAnimation.Set(montage.Clips[0], "visual.opacity", 4, 1);
            KeyframeAnimation.Set(montage.Clips[0], "visual.opacity", 4.4, .4);

            var package = PremiereXmlExport.Create(project, null);
            var alignedIn = new Rational(121 * denominator / numerator, 30) * speed;
            if (alignedIn != sourceIn)
                Assert.Contains("ajusta el recorte", Assert.Single(package.Warnings));
            else
                Assert.Empty(package.Warnings);
            var nodes = package.Document.Descendants("clipitem").ToArray();
            Assert.Equal(3, nodes.Length);
            Assert.All(nodes, item =>
            {
                Assert.Equal(254016000000L * alignedIn.N / alignedIn.D, (long)item.Element("pproTicksIn")!);
                Assert.Equal(254016000000L * alignedIn.N / alignedIn.D + 254016000000L, (long)item.Element("pproTicksOut")!);
                Assert.Equal((int)item.Element("end")! - (int)item.Element("start")!,
                    (int)item.Element("out")! - (int)item.Element("in")!);
                var graph = item.Descendants("parameter").Single(p => p.Element("parameterid")?.Value == "graphdict");
                var key = graph.Elements("keyframe").Single(k => k.Element("speedkfin") != null);
                Assert.Equal((decimal)alignedIn.N * 30 / alignedIn.D, (decimal)key.Element("value")!);
                var last = graph.Elements("keyframe").Single(k => k.Element("speedkfout") != null);
                Assert.Equal((decimal)numerator / denominator, (decimal)last.Element("value")! / (long)last.Element("when")!);
            });

            var interchange = Path.Combine(folder.FullName, "Roundtrip.xml");
            package.Document.Save(interchange);
            var result = PremiereXmlDocument.Read(interchange).ConvertSequence(0);
            Assert.Empty(result.Warnings);
            var restored = result.Project.ActiveSequence!;
            Assert.Equal(2, restored.Clips.Count);
            Assert.Equal(2, Assert.Single(restored.LinkGroups).ClipIds.Count);
            Assert.All(restored.Clips, clip =>
            {
                Assert.Equal(speed, clip.Speed);
                Assert.Equal(sourceIn, clip.SourceIn);
                Assert.Equal(duration, clip.Duration);
                Assert.Equal(Rational.Time(4), clip.TimelineStart);
            });
            Assert.Contains(restored.Clips, clip => clip.AudioChannelRouting == new AudioChannelRouting(0, 1));
            var resultPicture = restored.Clips.Single(clip => clip.KeyframeTracks.Count > 0);
            Assert.Equal([0, .4], resultPicture.KeyframeTracks.Single().Points.Select(point => point.TimeSeconds));

            foreach (var node in nodes)
            {
                node.Element("pproTicksIn")!.Remove();
                node.Element("pproTicksOut")!.Remove();
            }
            package.Document.Save(interchange);
            var fallback = PremiereXmlDocument.Read(interchange).ConvertSequence(0);
            Assert.All(fallback.Project.ActiveSequence!.Clips, clip => Assert.Equal(alignedIn, clip.SourceIn));

            var variable = package.Document.Descendants("parameter").Where(p => p.Element("parameterid")?.Value == "variablespeed");
            foreach (var parameter in variable) parameter.SetElementValue("value", 1);
            package.Document.Save(interchange);
            var unsupported = PremiereXmlDocument.Read(interchange).ConvertSequence(0);
            Assert.Contains(unsupported.Warnings, warning => warning.Contains("velocidad que requiere revisión"));
            Assert.All(unsupported.Project.ActiveSequence!.Clips, clip => Assert.Equal(Rational.One, clip.Speed));
        }
        finally { folder.Delete(recursive: true); }
    }
}

using Prometheus.Client.Services;
using Prometheus.Core.Model;
using Prometheus.Core.Primitives;
using Prometheus.Core.Storage;
using Prometheus.Core.Timeline;

namespace Prometheus.UnitTests;

public class ExportQueueStoreTests
{
    [Fact]
    public void ReopenedQueueKeepsThePreparedRevisionAndUnreadFailure()
    {
        var root = Path.Combine(Path.GetTempPath(), "prometheus-queue-test-" + Guid.NewGuid().ToString("N"));
        var project = ProjectStore.CreateNew("Estado capturado");
        var sequence = project.ActiveSequence!;
        var color = GeneratedSolidColor.Create("#556677", sequence.Width, sequence.Height);
        project.Assets.Add(color);
        ImportPlacement.PlaceAsset(project, color.Id, sequence.Tracks.First(t => t.Kind == "video").Id, 0);
        project.Revision = 11;
        sequence.MarkInSeconds = 1;
        sequence.MarkOutSeconds = 3;
        var id = Guid.NewGuid().ToString("N");
        var destination = Path.Combine(root, "snapshot.mp4");
        var job = new ExportQueueJob(id, destination, project.Id, project.Name, sequence.Id, sequence.Name, null,
            project.Revision, new(true, 12, 192), new(1, 3, [], []), sequence.Width, sequence.Height, DateTime.UtcNow);
        var failure = new ExportQueueFailure(Guid.NewGuid().ToString("N"), id, 11, DateTime.UtcNow, "Destino ocupado");
        try
        {
            using (var store = new ExportQueueStore(root))
            {
                Assert.Throws<IOException>(() => new ExportQueueStore(root));
                store.SaveSnapshot(id, ProjectStore.Clone(project), resourcePath: null);
                store.Save(new ExportQueueIndex([job], [failure]));
            }

            project.Revision = 12;
            sequence.MarkOutSeconds = 4;
            using var reopened = new ExportQueueStore(root);
            var index = reopened.Load();
            var prepared = Assert.Single(index.Jobs);
            Assert.Equal(id, prepared.Id);
            Assert.Equal(11, prepared.Revision);
            Assert.Equal(3, prepared.Inspection.EndSeconds);
            Assert.Equal(destination, prepared.OutputPath);
            Assert.Equal(failure, Assert.Single(index.Failures));
            var snapshot = ProjectStore.LoadTransactional(reopened.SnapshotPath(id), out var report);
            Assert.True(report.IsValid);
            Assert.Equal(11, snapshot.Revision);
            Assert.Equal(3, snapshot.ActiveSequence!.MarkOutSeconds);
            Assert.Equal("#556677", Assert.Single(snapshot.Assets).SolidColor);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}

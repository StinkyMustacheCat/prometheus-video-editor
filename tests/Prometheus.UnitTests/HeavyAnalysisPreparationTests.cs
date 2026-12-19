using Prometheus.Client.Services;

namespace Prometheus.UnitTests;

public class HeavyAnalysisPreparationTests
{
    [Fact]
    public async Task HeavyWorkerWaitsForAllRetirementsAndCanCancelBeforeStarting()
    {
        var coordinator = new HeavyAnalysisWork(null!, null!);
        var session = new HeavyAnalysisWork.Session(coordinator, "QA", "clip", "Preparando");
        try
        {
            var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            session.DeferStartUntil(first.Task);
            session.DeferStartUntil(second.Task);
            var ready = session.WaitForPreparationAsync();
            Assert.False(ready.IsCompleted);
            first.SetResult();
            Assert.False(ready.IsCompleted);
            second.SetResult();
            await ready.WaitAsync(TimeSpan.FromSeconds(2));

            session.DeferStartUntil(new TaskCompletionSource().Task);
            var waiting = session.WaitForPreparationAsync();
            session.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        }
        finally { session.DisposeSource(); }
    }
}

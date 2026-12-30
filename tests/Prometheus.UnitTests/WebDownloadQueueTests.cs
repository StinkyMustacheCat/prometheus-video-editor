using Prometheus.Client.Services;

namespace Prometheus.UnitTests;

public sealed class WebDownloadQueueTests
{
    [Fact]
    public async Task CancelledWaiterReturnsWithoutLettingTheNextDownloadOvertakeTheActiveOne()
    {
        var queue = new WebDownloadQueue();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var activeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var visited = new List<int>();
        var active = queue.RunAsync(async () =>
        {
            visited.Add(1);
            activeStarted.SetResult();
            await release.Task;
            return 1;
        }, default);
        await activeStarted.Task;
        using var cancellation = new CancellationTokenSource();
        var cancelled = queue.RunAsync(() => Task.FromResult(2), cancellation.Token);
        var next = queue.RunAsync(() => { visited.Add(3); return Task.FromResult(3); }, default);
        var last = queue.RunAsync(() => { visited.Add(4); return Task.FromResult(4); }, default);

        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        Assert.False(next.IsCompleted);
        Assert.False(last.IsCompleted);
        release.SetResult();
        await Task.WhenAll(active, next, last);

        Assert.Equal(new[] { 1, 3, 4 }, visited);
    }
}

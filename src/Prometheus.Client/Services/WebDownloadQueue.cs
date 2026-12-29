using System;
using System.Threading;
using System.Threading.Tasks;

namespace Prometheus.Client.Services;

internal sealed class WebDownloadQueue
{
    internal static WebDownloadQueue Shared { get; } = new();
    private readonly object _gate = new();
    private Task _tail = Task.CompletedTask;

    internal async Task<T> RunAsync<T>(Func<Task<T>> download, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task previous;
        lock (_gate)
        {
            previous = _tail;
            _tail = completed.Task;
        }

        try
        {
            await previous.WaitAsync(token);
            token.ThrowIfCancellationRequested();
            return await download();
        }
        finally
        {
            // A cancelled waiter can return immediately, but its successor must still wait for the active job.
            if (previous.IsCompleted) completed.SetResult();
            else _ = PassTurnAsync(previous, completed);
        }
    }

    private static async Task PassTurnAsync(Task previous, TaskCompletionSource completed)
    {
        await previous.ConfigureAwait(false);
        completed.SetResult();
    }
}

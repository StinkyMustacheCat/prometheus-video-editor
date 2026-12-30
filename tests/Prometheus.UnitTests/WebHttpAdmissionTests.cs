using System.Net;
using System.Net.Http.Headers;
using Prometheus.Client.Services;

namespace Prometheus.UnitTests;

public sealed class WebHttpAdmissionTests
{
    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, false)]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    public async Task ServerWaitBlocksOnlyItsOriginAndExplicitRetryWorksAtTheDeadline(HttpStatusCode status, bool absolute)
    {
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var first = now;
        var affected = new Uri("https://source.invalid/first.mp4");
        var other = new Uri("https://other.invalid/first.mp4");
        using var handler = new Fixture((request, _) =>
        {
            if (request.RequestUri != affected || now > first)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            var response = new HttpResponseMessage(status);
            response.Headers.RetryAfter = absolute ? new RetryConditionHeaderValue(first.AddSeconds(10))
                : new RetryConditionHeaderValue(TimeSpan.FromSeconds(10));
            return Task.FromResult(response);
        });
        using var http = new HttpClient(handler);
        var admission = new WebHttpAdmission(() => now);
        var failure = await Assert.ThrowsAsync<WebDownloadFailure>(() => admission.GetAsync(http, affected, default));
        Assert.Equal(first.AddSeconds(10), failure.RetryAfter);
        await Assert.ThrowsAsync<WebDownloadFailure>(() => admission.GetAsync(http, affected, default));
        Assert.Equal(1, handler.Calls);
        using var differentOrigin = await admission.GetAsync(http, other, default);
        Assert.Equal(HttpStatusCode.OK, differentOrigin.StatusCode);
        now = first.AddSeconds(10);
        using var retried = await admission.GetAsync(http, affected, default);
        Assert.Equal(HttpStatusCode.OK, retried.StatusCode);
        Assert.Equal(3, handler.Calls);
    }

    [Fact]
    public async Task ForbiddenStopsAndCancellationReachesTheTransport()
    {
        var transportEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transportCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new Fixture(async (request, token) =>
        {
            if (request.RequestUri!.AbsolutePath == "/forbidden")
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            using var registration = token.Register(() => transportCancelled.TrySetResult());
            transportEntered.SetResult();
            await transportCancelled.Task;
            throw new OperationCanceledException(token);
        });
        using var http = new HttpClient(handler);
        var admission = new WebHttpAdmission();
        var failure = await Assert.ThrowsAsync<WebDownloadFailure>(() =>
            admission.GetAsync(http, new Uri("https://source.invalid/forbidden"), default));
        Assert.Equal(WebFailureKind.Forbidden, failure.Kind);
        Assert.Equal(1, handler.Calls);

        using var cancellation = new CancellationTokenSource();
        var download = admission.GetAsync(http, new Uri("https://source.invalid/cancel"), cancellation.Token);
        await transportEntered.Task;
        cancellation.Cancel();
        await transportCancelled.Task;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download);
        Assert.Equal(2, handler.Calls);
    }

    private sealed class Fixture(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return respond(request, cancellationToken);
        }
    }
}

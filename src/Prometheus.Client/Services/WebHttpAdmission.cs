using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Prometheus.Client.Services;

internal sealed class WebHttpAdmission(Func<DateTimeOffset>? clock = null)
{
    private readonly Dictionary<string, DateTimeOffset> _waits = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset Now => clock?.Invoke() ?? DateTimeOffset.UtcNow;
    private static string Origin(Uri uri) => uri.GetLeftPart(UriPartial.Authority);

    internal async Task<HttpResponseMessage> GetAsync(HttpClient client, Uri uri, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_waits)
        {
            var now = Now;
            foreach (var key in new List<string>(_waits.Keys))
                if (_waits[key] <= now) _waits.Remove(key);
            if (_waits.TryGetValue(Origin(uri), out var due)) throw Waiting(due);
        }

        var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
        {
            using (response)
            {
                var now = Now;
                var header = response.Headers.RetryAfter;
                var end = header?.Date ?? now + (header?.Delta ?? TimeSpan.FromMinutes(1));
                var due = end > now ? end : now;
                lock (_waits)
                {
                    foreach (var origin in new[] { Origin(uri), Origin(response.RequestMessage?.RequestUri ?? uri) })
                        if (!_waits.TryGetValue(origin, out var current) || due > current) _waits[origin] = due;
                }

                throw new WebDownloadFailure(response.StatusCode == HttpStatusCode.TooManyRequests
                    ? WebFailureKind.RateLimit : WebFailureKind.Network,
                    $"HTTP {(int)response.StatusCode}. El siguiente intento está permitido a partir de {due.LocalDateTime:yyyy-MM-dd HH:mm:ss}.", due);
            }
        }
        if (response.StatusCode == HttpStatusCode.Forbidden)
        {
            response.Dispose();
            throw new WebDownloadFailure(WebFailureKind.Forbidden);
        }
        return response;
    }

    private static WebDownloadFailure Waiting(DateTimeOffset due) =>
        new(WebFailureKind.RateLimit, $"El servidor pidió esperar. Próximo intento a partir de {due.LocalDateTime:yyyy-MM-dd HH:mm:ss}.", due);
}

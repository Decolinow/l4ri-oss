using System.Net;

namespace Lari.AI.Observability.Logging.Sinks.Loki.Tests.Load;

/// <summary>A fake Loki that never answers until the request is cancelled.</summary>
internal sealed class StalledLoki : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
        return new HttpResponseMessage(HttpStatusCode.NoContent);
    }
}

/// <summary>A fake Loki that answers 204 after a fixed delay.</summary>
internal sealed class SlowLoki(TimeSpan latency) : HttpMessageHandler
{
    private long _requests;

    public long Requests => Interlocked.Read(ref _requests);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _requests);
        await Task.Delay(latency, cancellationToken).ConfigureAwait(false);
        return new HttpResponseMessage(HttpStatusCode.NoContent);
    }
}

/// <summary>A fake Loki that fails every request: 500, a transport error, 400 and 503 in turn.</summary>
internal sealed class FailingLoki : HttpMessageHandler
{
    private long _requests;

    public long Requests => Interlocked.Read(ref _requests);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var turn = Interlocked.Increment(ref _requests) % 4;
        return turn switch
        {
            0 => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)),
            1 => Task.FromException<HttpResponseMessage>(new HttpRequestException("connection refused")),
            2 => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)),
            _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)),
        };
    }
}

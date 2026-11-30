using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;

namespace Lari.AI.Observability.Logging.Sinks.Loki;

internal enum PushOutcome
{
    Success,
    Retryable,
    Rejected,
}

internal readonly record struct PushResult(PushOutcome Outcome, int? StatusCode = null, TimeSpan? RetryAfter = null);

/// <summary>Sends one push body to Loki and classifies the answer.</summary>
internal interface ILokiBatchSender
{
    Task<PushResult> SendAsync(byte[] body, CancellationToken cancellationToken);
}

/// <summary>A single push attempt over HTTP. No retry, no secrets in any message.</summary>
internal sealed class LokiHttpSender : ILokiBatchSender
{
    private readonly HttpClient _client;
    private readonly Uri _pushUri;
    private readonly string? _tenantId;
    private readonly TimeSpan _requestTimeout;
    private readonly AuthenticationHeaderValue? _authorization;
    private readonly bool _gzip;

    internal LokiHttpSender(HttpClient client, LokiSinkOptions options, AuthenticationHeaderValue? authorization = null)
    {
        _client = client;
        _pushUri = options.PushUri;
        _tenantId = options.TenantId;
        _requestTimeout = options.RequestTimeout;
        _authorization = authorization;
        _gzip = options.Compression == LokiCompression.Gzip;
    }

    public async Task<PushResult> SendAsync(byte[] body, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_requestTimeout);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, _pushUri) { Content = new ByteArrayContent(_gzip ? Compress(body) : body) };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            if (_gzip) request.Content.Headers.ContentEncoding.Add("gzip");
            request.Headers.Authorization = _authorization;
            if (!string.IsNullOrEmpty(_tenantId)) request.Headers.TryAddWithoutValidation("X-Scope-OrgID", _tenantId);

            using var response = await _client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);

            return Classify(response);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new PushResult(PushOutcome.Retryable);
        }
        catch (HttpRequestException)
        {
            return new PushResult(PushOutcome.Retryable);
        }
    }

    internal static byte[] Compress(byte[] body)
    {
        using var output = new MemoryStream(body.Length / 4 + 32);
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
            gzip.Write(body, 0, body.Length);
        return output.ToArray();
    }

    internal static PushResult Classify(HttpResponseMessage response)
    {
        var status = (int)response.StatusCode;
        if (response.IsSuccessStatusCode) return new PushResult(PushOutcome.Success, status);

        if (response.StatusCode == HttpStatusCode.TooManyRequests || status >= 500)
            return new PushResult(PushOutcome.Retryable, status, ParseRetryAfter(response));

        return new PushResult(PushOutcome.Rejected, status);
    }

    private static TimeSpan? ParseRetryAfter(HttpResponseMessage response)
    {
        var header = response.Headers.RetryAfter;
        if (header is null) return null;
        if (header.Delta is { } delta) return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
        if (header.Date is { } date)
        {
            var wait = date - DateTimeOffset.UtcNow;
            return wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
        }

        return null;
    }
}

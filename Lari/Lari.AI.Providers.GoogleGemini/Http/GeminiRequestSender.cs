using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using Lari.AI.Providers.GoogleGemini.Configuration;
using Lari.AI.Providers.GoogleGemini.Exceptions;

namespace Lari.AI.Providers.GoogleGemini.Http;

/// <summary>An answer accepted by the sender: the status and the bounded body.</summary>
internal sealed record GeminiHttpResponse(HttpStatusCode Status, byte[] Body);

/// <summary>An open streaming answer. Disposing it closes the connection and releases the call deadline.</summary>
internal sealed class GeminiStream(HttpResponseMessage response, Stream body, CancellationTokenSource deadline) : IDisposable
{
    public Stream Body { get; } = body;

    /// <summary>Fires when the call deadline passes or the caller cancels.</summary>
    public CancellationToken Token => deadline.Token;

    public void Dispose()
    {
        Body.Dispose();
        response.Dispose();
        deadline.Dispose();
    }
}

/// <summary>
/// Sends the Gemini API calls with the rules every call shares. One deadline covers the whole call, retries and waits
/// included. A 429 or 5xx answer is retried up to <see cref="GeminiOptions.MaxRetries"/> times after <c>Retry-After</c> or
/// an exponential delay (a caller that pays per call can ask for a 5xx to count as an unknown outcome, which is never
/// retried), but a wait longer than the host ceiling or than what is left of the deadline ends the call with
/// the failure instead. A timeout, or a transport failure after a connection existed, is never retried: the call may
/// already have been processed and billed, so it surfaces with <see cref="GeminiException.IsOutcomeUnknown"/> set.
/// A redirect is refused because the key would travel with it. The body is read within a byte cap.
/// </summary>
internal sealed class GeminiRequestSender(GeminiOptions options, HttpClient httpClient)
{
    public async Task<GeminiHttpResponse> SendAsync(
        Func<HttpRequestMessage> build,
        int timeoutSeconds,
        long maxBodyBytes,
        CancellationToken cancellationToken,
        Func<HttpStatusCode, bool>? accept = null,
        bool serverErrorIsOutcomeUnknown = false)
    {
        var total = TimeSpan.FromSeconds(Math.Max(1, timeoutSeconds));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(total);
        return await ExecuteAsync(build, total, deadline, accept, cancellationToken, async response =>
        {
            using (response)
            {
                var body = await ReadBoundedAsync(response.Content, maxBodyBytes, deadline.Token).ConfigureAwait(false);
                return new GeminiHttpResponse(response.StatusCode, body);
            }
        }, serverErrorIsOutcomeUnknown).ConfigureAwait(false);
    }

    /// <summary>
    /// Opens a streaming call: the same retry, deadline and error rules as <see cref="SendAsync"/> up to the first
    /// successful response header, then hands over the open body. The deadline keeps running for the whole stream, and a
    /// retry never happens once the body is open (a stream cut half way may already have produced billed output).
    /// </summary>
    public async Task<GeminiStream> OpenStreamAsync(
        Func<HttpRequestMessage> build, int timeoutSeconds, CancellationToken cancellationToken)
    {
        var total = TimeSpan.FromSeconds(Math.Max(1, timeoutSeconds));
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(total);
        try
        {
            return await ExecuteAsync(build, total, deadline, null, cancellationToken, async response =>
            {
                try
                {
                    var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
                    return new GeminiStream(response, stream, deadline);
                }
                catch
                {
                    response.Dispose();
                    throw;
                }
            }).ConfigureAwait(false);
        }
        catch
        {
            deadline.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The retry loop shared by the buffered and the streaming call. <paramref name="onSuccess"/> takes ownership of the
    /// response it is given.
    /// </summary>
    private async Task<T> ExecuteAsync<T>(
        Func<HttpRequestMessage> build,
        TimeSpan total,
        CancellationTokenSource deadline,
        Func<HttpStatusCode, bool>? accept,
        CancellationToken cancellationToken,
        Func<HttpResponseMessage, Task<T>> onSuccess,
        bool serverErrorIsOutcomeUnknown = false)
    {
        var clock = Stopwatch.StartNew();
        for (var attempt = 0; ; attempt++)
        {
            GeminiException failure;
            try
            {
                using var message = build();
                var response = await httpClient.SendAsync(
                    message, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
                var owned = false;
                try
                {
                    if (IsRedirect(response.StatusCode))
                    {
                        throw new GeminiException(
                            GeminiErrorCategory.RedirectRefused,
                            $"Gemini answered with a redirect ({(int)response.StatusCode}); redirects are never followed.",
                            response.StatusCode);
                    }

                    if (response.IsSuccessStatusCode || accept?.Invoke(response.StatusCode) == true)
                    {
                        owned = true;
                        return await onSuccess(response).ConfigureAwait(false);
                    }

                    failure = await GeminiErrorMapper.MapAsync(response, options.ApiKey, deadline.Token).ConfigureAwait(false);
                    if (serverErrorIsOutcomeUnknown && (int)response.StatusCode >= 500)
                    {
                        // The work may have been done and billed before the failure answer: never send it again.
                        failure = new GeminiException(
                            failure.Category, failure.Message, failure.StatusCode, failure.RetryAfter, isOutcomeUnknown: true);
                    }
                }
                finally
                {
                    if (!owned)
                    {
                        response.Dispose();
                    }
                }
            }
            catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
            {
                throw new GeminiException(
                    GeminiErrorCategory.OutcomeUnknown,
                    "The Gemini call did not finish in time; it may still have been processed and billed.",
                    isOutcomeUnknown: true,
                    innerException: exception);
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException && exception is not GeminiException)
            {
                var message = GeminiErrorMapper.Redact($"The Gemini call failed: {exception.Message}", options.ApiKey);
                if (exception is HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError
                    or HttpRequestError.SecureConnectionError or HttpRequestError.ProxyTunnelError })
                {
                    // The request never reached the service, so a retry cannot duplicate work.
                    failure = new GeminiException(GeminiErrorCategory.Unavailable, message);
                }
                else
                {
                    throw new GeminiException(
                        GeminiErrorCategory.OutcomeUnknown, message, isOutcomeUnknown: true);
                }
            }

            if (!failure.IsRetryable || attempt >= Math.Max(0, options.MaxRetries))
            {
                throw failure;
            }

            var delay = failure.RetryAfter ?? TimeSpan.FromSeconds(options.RetryBaseDelaySeconds * Math.Pow(2, attempt));
            if (delay > TimeSpan.FromSeconds(Math.Max(0, options.MaxRetryAfterSeconds)) || delay >= total - clock.Elapsed)
            {
                // Sleeping would only burn the deadline (or ask again too early); report the failure.
                throw failure;
            }

            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, deadline.Token).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Builds a request to the configured base URL with the key header and, for Interactions calls, the pinned revision.</summary>
    public HttpRequestMessage Create(HttpMethod method, string path, byte[]? json = null, bool revision = false)
    {
        var request = new HttpRequestMessage(method, new Uri($"{options.BaseUrl.TrimEnd('/')}{path}"));
        request.Headers.TryAddWithoutValidation("x-goog-api-key", options.ApiKey);
        if (revision)
        {
            request.Headers.TryAddWithoutValidation("Api-Revision", options.ApiRevision);
        }

        if (json is not null)
        {
            request.Content = new ByteArrayContent(json);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }

        return request;
    }

    private static bool IsRedirect(HttpStatusCode status)
        => (int)status is >= 300 and < 400;

    private static async Task<byte[]> ReadBoundedAsync(HttpContent content, long limit, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is { } declared && declared > limit)
        {
            throw TooLarge(limit);
        }

        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[81_920];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            // An undeclared length (chunked transfer) is enforced on the streamed count.
            if (buffer.Length + read > limit)
            {
                throw TooLarge(limit);
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static GeminiException TooLarge(long limit)
        => new(GeminiErrorCategory.ResponseTooLarge, $"The Gemini answer is larger than the {limit} byte cap.");
}

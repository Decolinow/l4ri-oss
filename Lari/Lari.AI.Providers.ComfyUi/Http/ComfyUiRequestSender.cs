using System.Net.Http.Headers;
using System.Net.Sockets;
using Lari.AI.Providers.ComfyUi.Configuration;
using Lari.AI.Providers.ComfyUi.Exceptions;

namespace Lari.AI.Providers.ComfyUi.Http;

/// <summary>
/// Sends the requests of one client with the rules they share: the Bearer token goes in the header (never in a URL),
/// each call has its own timeout, a redirect is never followed, and errors become <see cref="ComfyUiException"/> with
/// the token removed. A read (a GET) is retried a few times when the failure is transient; a write (the submit, a
/// queue delete) is never retried, because the job may already have been accepted.
/// </summary>
internal sealed class ComfyUiRequestSender(
    ComfyUiOptions options,
    Uri baseUrl,
    HttpClient httpClient,
    Func<TimeSpan, CancellationToken, Task> delay)
{
    public const int MaxReadRetries = 2;

    private static readonly TimeSpan RetryBaseDelay = TimeSpan.FromMilliseconds(250);

    public Uri BaseUrl => baseUrl;

    public string Token => options.AuthToken;

    /// <summary>Resolves a relative path such as <c>prompt</c> or <c>history/abc</c> against the base URL.</summary>
    public Uri Url(string relativePath, string? query = null)
    {
        var builder = new UriBuilder(new Uri(baseUrl, relativePath)) { Query = query ?? string.Empty };
        return builder.Uri;
    }

    public async Task<T> SendAsync<T>(
        Func<HttpRequestMessage> build,
        Func<HttpResponseMessage, CancellationToken, Task<T>> read,
        bool isRead,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            ComfyUiException failure;
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                limit.CancelAfter(timeout);
                try
                {
                    using var message = build();
                    if (!string.IsNullOrEmpty(options.AuthToken))
                    {
                        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.AuthToken);
                    }

                    using var response = await httpClient.SendAsync(
                        message, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
                    if (response.IsSuccessStatusCode)
                    {
                        return await read(response, limit.Token).ConfigureAwait(false);
                    }

                    failure = await ComfyUiErrorMapper.MapAsync(response, options.AuthToken, isRead, limit.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
                {
                    failure = new ComfyUiException(
                        "The ComfyUI call did not finish in time; the job may still be running.",
                        ComfyUiErrorCategory.Timeout,
                        isOutcomeUnknown: !isRead,
                        innerException: exception);
                }
                catch (HttpRequestException exception) when (exception is not ComfyUiException)
                {
                    var refused = exception.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionRefused };
                    failure = new ComfyUiException(
                        ComfyUiErrorMapper.Redact($"The ComfyUI call failed: {exception.Message}", options.AuthToken),
                        ComfyUiErrorCategory.Unavailable,
                        isOutcomeUnknown: !isRead && !refused);
                }
            }

            if (!isRead || !failure.IsTransient || attempt >= MaxReadRetries)
            {
                throw failure;
            }

            await delay(TimeSpan.FromTicks(RetryBaseDelay.Ticks << attempt), cancellationToken).ConfigureAwait(false);
        }
    }
}

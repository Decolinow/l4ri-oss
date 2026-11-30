using Lari.AI.Providers.ElevenLabs.Configuration;
using Lari.AI.Providers.ElevenLabs.Exceptions;

namespace Lari.AI.Providers.ElevenLabs.Http;

/// <summary>
/// Sends ElevenLabs requests with the rules every client of the package shares. A rate-limit (429, 409) or server
/// (5xx) answer is retried up to <see cref="ElevenLabsOptions.MaxRetries"/> times after <c>Retry-After</c> or an
/// exponential delay. A timeout after the request was sent is not retried: the call may already have been billed, so
/// it surfaces as an exception with <see cref="ElevenLabsException.IsOutcomeUnknown"/> set.
/// </summary>
internal sealed class ElevenLabsRequestSender(ElevenLabsOptions options, HttpClient httpClient)
{
    /// <summary>
    /// Sends the request built by <paramref name="build"/> (a new message for each attempt) and passes a successful
    /// response to <paramref name="read"/> inside the per-call timeout.
    /// </summary>
    public async Task<T> SendAsync<T>(
        Func<HttpRequestMessage> build,
        Func<HttpResponseMessage, CancellationToken, Task<T>> read,
        string? notFoundSubject,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            ElevenLabsException? failure;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, options.TimeoutSeconds)));
                try
                {
                    using var message = build();
                    using var response = await httpClient.SendAsync(
                        message, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                    if (response.IsSuccessStatusCode)
                    {
                        return await read(response, timeout.Token).ConfigureAwait(false);
                    }

                    failure = await ElevenLabsErrorMapper.MapAsync(
                        response, options.ApiKey, notFoundSubject, timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new ElevenLabsException(
                        "The ElevenLabs call did not finish in time; it may still have been processed and billed.",
                        ElevenLabsErrorCategory.Unknown,
                        isOutcomeUnknown: true,
                        innerException: exception);
                }
                catch (HttpRequestException exception) when (exception is not ElevenLabsException)
                {
                    throw new ElevenLabsException(
                        ElevenLabsErrorMapper.Redact($"The ElevenLabs call failed: {exception.Message}", options.ApiKey),
                        ElevenLabsErrorCategory.Unavailable,
                        isOutcomeUnknown: true,
                        innerException: null);
                }
            }

            var retryable = failure.Category is ElevenLabsErrorCategory.RateLimited or ElevenLabsErrorCategory.Unavailable;
            if (!retryable || attempt >= options.MaxRetries)
            {
                throw failure;
            }

            var delay = failure.RetryAfter
                ?? TimeSpan.FromSeconds(options.RetryBaseDelaySeconds * Math.Pow(2, attempt));
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}

using System.Net;
using Lari.AI.Providers.Fal.Configuration;
using Lari.AI.Providers.Fal.Exceptions;

namespace Lari.AI.Providers.Fal.Http;

/// <summary>
/// Sends fal requests with the rules every call of the package shares. A rate-limit (429) or server (5xx) answer is
/// retried up to <see cref="MaxRetries"/> times after <c>Retry-After</c> (never longer than <see cref="FalOptions.MaxRetryAfterSeconds"/>:
/// a longer request fails at once) or an exponential delay; a 5xx answer is retried only for a call that is safe to
/// repeat (GET, PUT), because a create without an idempotency key may already be queued and billed. A timeout after the
/// request was sent is never retried: the call may already have been billed, so it surfaces as an exception with
/// <see cref="FalException.IsOutcomeUnknown"/> set.
/// </summary>
internal sealed class FalRequestSender(FalOptions options, HttpClient httpClient)
{
    public const int MaxRetries = 3;

    /// <summary>Longest wait before a retry; a <c>Retry-After</c> above <see cref="MaxRetryAfter"/> ends the call with the rate-limit failure.</summary>
    private TimeSpan MaxRetryAfter => TimeSpan.FromSeconds(Math.Max(1, options.MaxRetryAfterSeconds));

    /// <summary>
    /// Sends the request built by <paramref name="build"/> (a new message for each attempt) and passes the response to
    /// <paramref name="read"/> inside the per-call timeout. A status for which <paramref name="accept"/> returns true
    /// is passed to <paramref name="read"/> even when it is not a success status.
    /// </summary>
    public async Task<T> SendAsync<T>(
        Func<HttpRequestMessage> build,
        Func<HttpResponseMessage, CancellationToken, Task<T>> read,
        CancellationToken cancellationToken,
        Func<HttpStatusCode, bool>? accept = null)
    {
        for (var attempt = 0; ; attempt++)
        {
            FalException failure;
            var safeToRepeat = true;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, options.TimeoutSeconds)));
                try
                {
                    using var message = build();
                    safeToRepeat = message.Method != HttpMethod.Post && message.Method != HttpMethod.Patch;
                    using var response = await httpClient.SendAsync(
                        message, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                    if (response.IsSuccessStatusCode || accept?.Invoke(response.StatusCode) == true)
                    {
                        return await read(response, timeout.Token).ConfigureAwait(false);
                    }

                    failure = await FalErrorMapper.MapAsync(response, options.ApiKey, timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new FalException(
                        "The fal call did not finish in time; it may still have been processed and billed.",
                        FalErrorCategory.Unknown,
                        isOutcomeUnknown: true,
                        innerException: exception);
                }
                catch (HttpRequestException exception) when (exception is not FalException)
                {
                    throw new FalException(
                        FalErrorMapper.Redact($"The fal call failed: {exception.Message}", options.ApiKey),
                        FalErrorCategory.Unavailable,
                        isOutcomeUnknown: true);
                }
            }

            if (failure.Category is FalErrorCategory.Unavailable && !safeToRepeat)
            {
                throw new FalException(
                    failure.Message,
                    failure.Category,
                    failure.StatusCode,
                    failure.RetryAfter,
                    isOutcomeUnknown: true,
                    innerException: failure);
            }

            var retryable = failure.Category is FalErrorCategory.RateLimited or FalErrorCategory.Unavailable;
            if (!retryable || attempt >= MaxRetries)
            {
                throw failure;
            }

            var delay = failure.RetryAfter ?? TimeSpan.FromSeconds(Math.Pow(2, attempt));
            if (delay > MaxRetryAfter)
            {
                throw failure;
            }

            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}

using Lari.AI.Providers.HeyGen.Configuration;
using Lari.AI.Providers.HeyGen.Exceptions;

namespace Lari.AI.Providers.HeyGen.Http;

/// <summary>
/// Sends HeyGen requests with the rules every call of the package shares. A 429, a 5xx or a 409 that means "wait"
/// (<c>resource_not_ready</c>, <c>request_in_progress</c>) is retried up to <see cref="MaxRetries"/> times after
/// <c>Retry-After</c> (never longer than <see cref="HeyGenOptions.MaxRetryAfterSeconds"/>: a longer request fails at once) or an exponential
/// delay; a 5xx answer is retried only when the caller says the call is safe to repeat. A timeout after the request was sent is retried once only when the
/// caller says the call is safe to repeat (a read, or a create with an idempotency key); otherwise it surfaces with
/// <see cref="HeyGenException.IsOutcomeUnknown"/> set, because the call may already have been billed.
/// </summary>
internal sealed class HeyGenRequestSender(HeyGenOptions options, HttpClient httpClient)
{
    public const int MaxRetries = 3;

    /// <summary>Longest wait before a retry; a <c>Retry-After</c> above <see cref="MaxRetryAfter"/> ends the call with the rate-limit failure.</summary>
    private TimeSpan MaxRetryAfter => TimeSpan.FromSeconds(Math.Max(1, options.MaxRetryAfterSeconds));

    public async Task<T> SendAsync<T>(
        Func<HttpRequestMessage> build,
        Func<HttpResponseMessage, CancellationToken, Task<T>> read,
        bool safeToRepeat,
        CancellationToken cancellationToken)
    {
        var timeoutRetries = 0;
        for (var attempt = 0; ; attempt++)
        {
            HeyGenException failure;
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

                    failure = await HeyGenErrorMapper.MapAsync(response, options.ApiKey, timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
                {
                    failure = new HeyGenException(
                        "The HeyGen call did not finish in time; it may still have been processed and billed.",
                        HeyGenErrorCategory.Unknown,
                        isOutcomeUnknown: true,
                        innerException: exception);
                    if (!safeToRepeat || timeoutRetries++ >= 1)
                    {
                        throw failure;
                    }

                    continue;
                }
                catch (HttpRequestException exception) when (exception is not HeyGenException)
                {
                    throw new HeyGenException(
                        HeyGenErrorMapper.Redact($"The HeyGen call failed: {exception.Message}", options.ApiKey),
                        HeyGenErrorCategory.Unavailable,
                        isOutcomeUnknown: true);
                }
            }

            if (failure.Category is HeyGenErrorCategory.Unavailable && !safeToRepeat)
            {
                throw new HeyGenException(
                    failure.Message,
                    failure.Category,
                    failure.StatusCode,
                    failure.ErrorCode,
                    failure.RetryAfter,
                    isOutcomeUnknown: true,
                    innerException: failure);
            }

            var retryable = failure.Category is HeyGenErrorCategory.NotReady
                or HeyGenErrorCategory.RateLimited or HeyGenErrorCategory.Unavailable;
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

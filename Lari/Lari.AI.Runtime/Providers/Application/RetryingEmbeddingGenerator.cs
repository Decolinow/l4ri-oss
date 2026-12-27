using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Shared.Errors;
using Microsoft.Extensions.AI;

namespace Lari.AI.Runtime.Providers.Application;

/// <summary>
/// Repeats an embedding call that failed because the provider could not serve it now (an unreachable host, a timeout, HTTP 408, 429 or 5xx,
/// or a <see cref="LariException"/> of the category <see cref="LariErrorCategory.ModelUnavailable"/> or <see cref="LariErrorCategory.RateLimited"/>).
/// A refusal of the request itself, an exhausted quota or a cancelled call is never repeated. The wait follows <see cref="ModelCallRetryPolicy"/>:
/// the base delay doubled for each repeat, the wait a provider asked for, and jitter; a provider that asks for more than
/// <see cref="ModelCallRetryPolicy.MaximumRetryAfter"/> is not waited for. One policy for every embedding client, so a provider whose own client does
/// not repeat a request does not fail an ingestion on a passing error.
/// </summary>
public sealed class RetryingEmbeddingGenerator : DelegatingEmbeddingGenerator<string, Embedding<float>>
{
    private readonly int _maxRetries;
    private readonly TimeSpan _baseDelay;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    /// <summary>Creates the decorator.</summary>
    /// <param name="inner">The generator that makes the call.</param>
    /// <param name="maxRetries">How many times a failed call is repeated; 0 repeats nothing. Default 2.</param>
    /// <param name="baseDelay">The wait before the first repeat; each further repeat waits twice as long. Default 1 second.</param>
    /// <param name="delay">How the wait is made; <see cref="Task.Delay(TimeSpan, CancellationToken)"/> by default. A test passes its own.</param>
    public RetryingEmbeddingGenerator(
        IEmbeddingGenerator<string, Embedding<float>> inner,
        int maxRetries = 2,
        TimeSpan? baseDelay = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
        : base(inner)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxRetries);
        _maxRetries = maxRetries;
        _baseDelay = baseDelay is { } value && value >= TimeSpan.Zero ? value : TimeSpan.FromSeconds(1);
        _delay = delay ?? Task.Delay;
    }

    /// <inheritdoc />
    public override async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        // The input is read once, so a lazy sequence is not consumed twice by the repeat.
        var inputs = values as IReadOnlyList<string> ?? values.ToList();
        for (var repeat = 1; ; repeat++)
        {
            try
            {
                return await base.GenerateAsync(inputs, options, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (repeat <= _maxRetries
                && !cancellationToken.IsCancellationRequested
                && IsTransient(exception)
                && ModelCallRetryPolicy.IsWorthWaitingFor(exception))
            {
                var wait = ModelCallRetryPolicy.DelayBefore(
                    repeat, _baseDelay, ModelCallRetryPolicy.RetryAfterOf(exception), Random.Shared.NextDouble());
                await _delay(wait, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Whether <paramref name="exception"/> (or one it wraps) says the provider could not serve the call now and the same call may work a moment later.</summary>
    public static bool IsTransient(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            switch (current)
            {
                case TaskCanceledException:
                    // An HTTP timeout; a call the caller cancelled never reaches this check.
                    return true;
                case OperationCanceledException:
                    return false;
                case LariException lari:
                    return lari.Category is LariErrorCategory.ModelUnavailable or LariErrorCategory.RateLimited;
                case HttpRequestException http:
                    return http.StatusCode is null || ModelCallRetryPolicy.IsTransientStatus(http.StatusCode.Value) || (int)http.StatusCode >= 500;
                case TimeoutException:
                    return true;
            }
        }

        return false;
    }
}

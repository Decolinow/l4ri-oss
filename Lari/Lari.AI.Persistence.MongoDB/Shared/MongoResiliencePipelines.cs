using MongoDB.Driver;
using Polly;
using Polly.Retry;

namespace Lari.AI.Persistence.MongoDB.Shared;

/// <summary>
/// a shared, exponential-backoff retry policy
/// for transient MongoDB failures (dropped connections, not-primary during a
/// replica-set election, server-side execution timeouts). This does not
/// duplicate the MongoDB driver's own built-in "retryable writes"/"retryable
/// reads" (enabled by default for single-statement operations against a
/// replica set — one immediate retry, no backoff, and not applicable to
/// multi-document operations like <c>DeleteManyAsync</c>/<c>UpdateManyAsync</c>
/// or to index creation). This pipeline adds a further, configurable,
/// backed-off retry on top of that for operations the driver's built-in
/// mechanism doesn't cover, or where the first automatic retry also failed.
///
/// Applied so far to <c>MongoChatSessionStore</c> as the reference implementation; the same
/// <c>ExecuteAsync</c> calls can be
/// dropped into the remaining Mongo stores using the identical pattern.
/// </summary>
public static class MongoResiliencePipelines
{
    /// <summary>
    /// Retries up to 3 times with jittered exponential backoff (starting at
    /// 50ms) on exceptions that represent a transient MongoDB failure, not a
    /// logic/data error. Deliberately excludes <see cref="MongoWriteException"/>
    /// (e.g. a duplicate-key violation is not transient — retrying it just
    /// repeats the same failure) and any non-Mongo exception.
    /// </summary>
    public static readonly ResiliencePipeline Transient = new ResiliencePipelineBuilder()
        .AddRetry(new RetryStrategyOptions
        {
            ShouldHandle = new PredicateBuilder().Handle<Exception>(IsTransient),
            MaxRetryAttempts = 3,
            BackoffType = DelayBackoffType.Exponential,
            Delay = TimeSpan.FromMilliseconds(50),
            UseJitter = true
        })
        .Build();

    private static bool IsTransient(Exception exception) => exception switch
    {
        MongoConnectionException => true,
        MongoNotPrimaryException => true,
        MongoNodeIsRecoveringException => true,
        MongoExecutionTimeoutException => true,
        TimeoutException => true,
        _ => false
    };
}

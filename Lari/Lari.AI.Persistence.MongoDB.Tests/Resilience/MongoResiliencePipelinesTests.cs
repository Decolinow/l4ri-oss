using Lari.AI.Persistence.MongoDB.Shared;
using Xunit;

namespace Lari.AI.Persistence.MongoDB.Tests.Resilience;

/// <summary>
/// pins the retry/no-retry classification for
/// <see cref="MongoResiliencePipelines.Transient"/> — it must retry genuinely
/// transient MongoDB failures, but must not retry exceptions unrelated to a
/// transient Mongo failure (e.g. a data/logic error, which would just repeat
/// the same failure on retry).
///
/// A real <c>MongoWriteException</c> (the duplicate-key case
/// <see cref="MongoResiliencePipelines.Transient"/> is specified to exclude)
/// isn't practically constructible here: <c>MongoDB.Driver.WriteError</c> has
/// no public constructor. The "unrelated exception isn't retried" test below
/// exercises the same not-in-the-handled-set code path.
/// </summary>
public sealed class MongoResiliencePipelinesTests
{
    [Fact]
    public async Task Transient_RetriesKnownTransientMongoException()
    {
        var attempts = 0;
        var connectionId = new global::MongoDB.Driver.Core.Connections.ConnectionId(
            new global::MongoDB.Driver.Core.Servers.ServerId(
                new global::MongoDB.Driver.Core.Clusters.ClusterId(),
                new System.Net.DnsEndPoint("localhost", 27017)));

        var result = await MongoResiliencePipelines.Transient.ExecuteAsync(async _ =>
        {
            attempts++;
            if (attempts < 3)
            {
                throw new global::MongoDB.Driver.MongoExecutionTimeoutException(connectionId, "simulated timeout");
            }

            await Task.CompletedTask;
            return "ok";
        }, TestContext.Current.CancellationToken);

        Assert.Equal("ok", result);
        Assert.Equal(3, attempts);
    }

    [Fact]
    public async Task Transient_RetriesSystemTimeoutException()
    {
        var attempts = 0;

        var result = await MongoResiliencePipelines.Transient.ExecuteAsync(async _ =>
        {
            attempts++;
            if (attempts < 2)
            {
                throw new TimeoutException("simulated timeout");
            }

            await Task.CompletedTask;
            return "ok";
        }, TestContext.Current.CancellationToken);

        Assert.Equal("ok", result);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task Transient_DoesNotRetryUnrelatedExceptions()
    {
        var attempts = 0;

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await MongoResiliencePipelines.Transient.ExecuteAsync<object?>(async _ =>
            {
                attempts++;
                await Task.CompletedTask;
                throw new InvalidOperationException("not a transient Mongo failure");
            }, TestContext.Current.CancellationToken));

        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task Transient_GivesUpAfterMaxRetryAttempts()
    {
        var attempts = 0;

        await Assert.ThrowsAsync<TimeoutException>(async () =>
            await MongoResiliencePipelines.Transient.ExecuteAsync<object?>(async _ =>
            {
                attempts++;
                await Task.CompletedTask;
                throw new TimeoutException("always times out");
            }, TestContext.Current.CancellationToken));

        // MaxRetryAttempts = 3 -> 1 initial attempt + 3 retries = 4 total.
        Assert.Equal(4, attempts);
    }
}

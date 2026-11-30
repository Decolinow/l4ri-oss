using Lari.AI.Core.Observability.Domain;
using Lari.AI.Graph.Neo4j.Storage;
using Lari.AI.Runtime.Tests.Agents.Execution.Domain;
using Moq;
using Neo4j.Driver;
using Xunit;

namespace Lari.AI.Runtime.Tests.Observability;

/// <summary>
/// Neo4j and the shared timing helper: the driver proxy times a session's read, write and run calls into
/// <c>lari.store.duration</c> and <c>lari.store.errors</c> with <c>store=neo4j</c> and a fixed command, forwards everything else untouched, and
/// leaves the caller's task and exception as they were.
/// </summary>
[Collection(RuntimeTelemetryCollection.Name)]
public sealed class StoreLatencyMetricsTests
{
    private static readonly string[] Instruments = ["lari.store.duration", "lari.store.errors"];

    private static (IDriver Driver, Mock<IAsyncSession> Session) NewDriver()
    {
        var session = new Mock<IAsyncSession>();
        var driver = new Mock<IDriver>();
        driver.Setup(d => d.AsyncSession()).Returns(session.Object);
        driver.Setup(d => d.AsyncSession(It.IsAny<Action<SessionConfigBuilder>>())).Returns(session.Object);
        return (Neo4jDriverMetrics.Wrap(driver.Object), session);
    }

    private static MetricRecorder Recorder() => new(Instruments, StoreMetrics.MeterName);

    [Fact]
    public async Task AReadAndAWriteTransaction_AreTimedAsReadAndWrite_WithTheFixedLabels()
    {
        using var recorder = Recorder();
        var (driver, session) = NewDriver();
        session.Setup(s => s.ExecuteReadAsync(It.IsAny<Func<IAsyncQueryRunner, Task<int>>>(), It.IsAny<Action<TransactionConfigBuilder>>()))
            .Returns(async () => { await Task.Delay(5); return 7; });
        session.Setup(s => s.ExecuteWriteAsync(It.IsAny<Func<IAsyncQueryRunner, Task<int>>>(), It.IsAny<Action<TransactionConfigBuilder>>()))
            .Returns(Task.FromResult(8));

        var session2 = driver.AsyncSession(config => { });
        var read = await session2.ExecuteReadAsync(_ => Task.FromResult(7));
        var write = await session2.ExecuteWriteAsync(_ => Task.FromResult(8));

        Assert.Equal(7, read);
        Assert.Equal(8, write);
        Assert.Equal(["read", "write"], recorder.Of("lari.store.duration").Select(m => m.Tags["command"]).Order(StringComparer.Ordinal).ToArray());
        foreach (var measurement in recorder.Of("lari.store.duration"))
        {
            Assert.Equal(["collection_group", "command", "store"], measurement.Tags.Keys.Order(StringComparer.Ordinal).ToArray());
            Assert.Equal("neo4j", measurement.Tags["store"]);
            Assert.Equal("retrieval", measurement.Tags["collection_group"]);
            Assert.Contains(measurement.Tags["command"], StoreMetricLabels.Neo4jCommands);
        }

        Assert.DoesNotContain(recorder.Of("lari.store.errors"), _ => true);
    }

    [Fact]
    public async Task ARunThatFails_CountsAnError_AndTheCallerStillSeesItsException()
    {
        using var recorder = Recorder();
        var (driver, session) = NewDriver();
        session.Setup(s => s.RunAsync(It.IsAny<string>(), It.IsAny<Action<TransactionConfigBuilder>>()))
            .Returns(Task.FromException<IResultCursor>(new InvalidOperationException("server unavailable")));

        var opened = driver.AsyncSession();
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => opened.RunAsync("MATCH (n) RETURN n"));

        Assert.Equal("server unavailable", failure.Message);
        var error = Assert.Single(recorder.Of("lari.store.errors"));
        Assert.Equal("run", error.Tags["command"]);
        Assert.Equal("neo4j", error.Tags["store"]);
        Assert.Single(recorder.Of("lari.store.duration"));
    }

    [Fact]
    public async Task ASynchronousThrow_IsRecordedAndRethrownWithItsOwnType()
    {
        using var recorder = Recorder();
        var (driver, session) = NewDriver();
        session.Setup(s => s.RunAsync(It.IsAny<string>(), It.IsAny<Action<TransactionConfigBuilder>>())).Throws(new ArgumentException("bad query"));

        var opened = driver.AsyncSession();

        await Assert.ThrowsAsync<ArgumentException>(async () => await opened.RunAsync("RETURN 1"));
        Assert.Single(recorder.Of("lari.store.errors"));
    }

    [Fact]
    public async Task ACancelledCall_IsTimedButIsNotAnError()
    {
        using var recorder = Recorder();
        var (driver, session) = NewDriver();
        session.Setup(s => s.ExecuteReadAsync(It.IsAny<Func<IAsyncQueryRunner, Task<int>>>(), It.IsAny<Action<TransactionConfigBuilder>>()))
            .Returns(Task.FromCanceled<int>(new CancellationToken(canceled: true)));
        var opened = driver.AsyncSession();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opened.ExecuteReadAsync(_ => Task.FromResult(1)));

        Assert.Single(recorder.Of("lari.store.duration"));
        Assert.Empty(recorder.Of("lari.store.errors"));
    }

    [Fact]
    public async Task OtherMembers_AreForwardedAndNotTimed_AndWrappingTwiceChangesNothing()
    {
        using var recorder = Recorder();
        var (driver, session) = NewDriver();
        session.Setup(s => s.CloseAsync()).Returns(Task.CompletedTask);
        var opened = driver.AsyncSession();

        await opened.CloseAsync();

        session.Verify(s => s.CloseAsync(), Times.Once);
        Assert.Empty(recorder.Of("lari.store.duration"));
        Assert.Same(driver, Neo4jDriverMetrics.Wrap(driver));
    }

    [Fact]
    public async Task MeasureAsync_RecordsTheDuration_AndAnErrorOnlyWhenTheCallThrows()
    {
        using var recorder = Recorder();

        var value = await StoreMetrics.MeasureAsync(StoreMetrics.StoreQdrant, "search", "retrieval", () => Task.FromResult(3));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            StoreMetrics.MeasureAsync(StoreMetrics.StoreQdrant, "upsert", "retrieval", () => Task.FromException(new InvalidOperationException("down"))));

        Assert.Equal(3, value);
        Assert.Equal(2, recorder.Of("lari.store.duration").Count);
        var error = Assert.Single(recorder.Of("lari.store.errors"));
        Assert.Equal("upsert", error.Tags["command"]);
        Assert.Equal("qdrant", error.Tags["store"]);
    }
}

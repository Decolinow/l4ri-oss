using System.Diagnostics.Metrics;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Shared.Concurrency;
using Microsoft.Extensions.Configuration;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Application;

/// <summary>A01-2: the ledger writer retries, parks a row in the durable outbox when the store stays down, and replays it later.</summary>
[Collection(Lari.AI.Runtime.Tests.Agents.Execution.Domain.RuntimeTelemetryCollection.Name)]
public sealed class UsageLedgerWriterTests : IDisposable
{
    private const string Tenant = "tenant-1";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lari-ledger-outbox-" + Guid.NewGuid().ToString("N"));
    private readonly UsageLedgerOptions _options = new() { WriteRetries = 3, RetryBaseDelayMs = 10 };
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch (IOException) { }
    }

    private static EmbeddingUsageRecord Row(EmbeddingUsagePurpose purpose = EmbeddingUsagePurpose.ChatCompletion)
        => new(Guid.NewGuid(), Tenant, purpose, 10, ModuleName: "p", Model: "m", Timestamp: DateTimeOffset.UtcNow);

    private UsageLedgerOutbox Outbox(string? instance = null, long maxBytes = 1024 * 1024)
        => new(_root, maxBytes, instance ?? "pod-a");

    /// <summary>Records <c>lari.ledger.write_failures</c> for the life of the test.</summary>
    private sealed class FailureCounter : IDisposable
    {
        private readonly MeterListener _listener = new();
        public List<(string Outcome, string Purpose)> Seen { get; } = [];

        public FailureCounter()
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter == LariDiagnostics.Meter && instrument.Name == "lari.ledger.write_failures")
                    listener.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
            {
                string? outcome = null, purpose = null;
                foreach (var tag in tags)
                {
                    if (tag.Key == "outcome") outcome = tag.Value?.ToString();
                    if (tag.Key == "purpose") purpose = tag.Value?.ToString();
                }
                lock (Seen) Seen.Add((outcome ?? "", purpose ?? ""));
            });
            _listener.Start();
        }

        public void Dispose() => _listener.Dispose();
    }

    private sealed class FlakyStore(IEmbeddingUsageStore inner, int failures) : IEmbeddingUsageStore
    {
        public int Attempts { get; private set; }

        public int Failures { get; set; } = failures;

        public ValueTask RecordAsync(EmbeddingUsageRecord record, CancellationToken cancellationToken = default)
        {
            Attempts++;
            if (Failures != 0)
            {
                if (Failures > 0) Failures--;
                throw new InvalidOperationException("the ledger store is down");
            }

            return inner.RecordAsync(record, cancellationToken);
        }

        public ValueTask<IReadOnlyList<EmbeddingUsageRecord>> ListAsync(
            string tenantId, string? userId = null, string? agentId = null, DateTimeOffset? since = null,
            DateTimeOffset? until = null, int limit = 5000, CancellationToken cancellationToken = default)
            => inner.ListAsync(tenantId, userId, agentId, since, until, limit, cancellationToken);
    }

    [Fact]
    public async Task AStoreThatFailsTwiceThenSucceedsWritesTheRowOnceAfterTwoRetries()
    {
        var inner = new InMemoryEmbeddingUsageStore();
        var store = new FlakyStore(inner, failures: 2);
        var outbox = Outbox();
        using var counter = new FailureCounter();
        var writer = new UsageLedgerWriter(store, _options, outbox);

        await writer.WriteAsync(Row(), Token);

        Assert.Equal(3, store.Attempts);
        Assert.Single(await inner.ListAsync(Tenant, cancellationToken: Token));
        Assert.Empty(outbox.ListOwn());
        Assert.Empty(counter.Seen);
    }

    [Fact]
    public async Task AStoreThatAlwaysFailsParksTheRowAndTheCallerCarriesOn()
    {
        var inner = new InMemoryEmbeddingUsageStore();
        var store = new FlakyStore(inner, failures: -1);
        var outbox = Outbox();
        using var counter = new FailureCounter();
        var writer = new UsageLedgerWriter(store, _options, outbox);
        var row = Row(EmbeddingUsagePurpose.Reranking);

        await writer.WriteAsync(row, Token); // does not throw

        Assert.Equal(4, store.Attempts); // the write and three retries
        Assert.Empty(await inner.ListAsync(Tenant, cancellationToken: Token));
        var file = Assert.Single(outbox.ListOwn());
        Assert.Contains(row.Id.ToString("N"), file);
        Assert.Equal(1, outbox.PendingCount());
        Assert.Equal(("parked", nameof(EmbeddingUsagePurpose.Reranking)), Assert.Single(counter.Seen));
    }

    [Fact]
    public async Task ParkedRowsAreReplayedOnceAfterRecoveryAndTheFilesAreDeleted()
    {
        var inner = new InMemoryEmbeddingUsageStore();
        var store = new FlakyStore(inner, failures: -1);
        var outbox = Outbox();
        var writer = new UsageLedgerWriter(store, _options, outbox);
        await writer.WriteAsync(Row(), Token);
        await writer.WriteAsync(Row(), Token);
        var replay = new UsageLedgerOutboxReplayService(outbox, _options, store);

        // Still down: nothing is written and nothing is dropped.
        Assert.Equal(0, await replay.ReplayAsync(Token));
        Assert.Equal(2, outbox.ListOwn().Count);

        store.Failures = 0;
        Assert.Equal(2, await replay.ReplayAsync(Token));

        Assert.Equal(2, (await inner.ListAsync(Tenant, cancellationToken: Token)).Count);
        Assert.Empty(outbox.ListOwn());
    }

    [Fact]
    public async Task ReplayingARowThatWasWrittenAfterAllIsANoOp()
    {
        var inner = new InMemoryEmbeddingUsageStore();
        var outbox = Outbox();
        var row = Row();
        Assert.True(outbox.TryPark(row));
        await inner.RecordAsync(row, Token); // the first write got through although the caller saw a failure

        await new UsageLedgerOutboxReplayService(outbox, _options, inner).ReplayAsync(Token);

        Assert.Single(await inner.ListAsync(Tenant, cancellationToken: Token));
        Assert.Empty(outbox.ListOwn());
    }

    [Fact]
    public async Task AnOutboxOverItsCapLosesTheRowVisibly()
    {
        var store = new FlakyStore(new InMemoryEmbeddingUsageStore(), failures: -1);
        var outbox = Outbox(maxBytes: 1); // not even one row fits
        using var counter = new FailureCounter();
        var writer = new UsageLedgerWriter(store, _options, outbox);

        await writer.WriteAsync(Row(EmbeddingUsagePurpose.MemorySearch), Token);

        Assert.Empty(outbox.ListOwn());
        Assert.Equal(("lost", nameof(EmbeddingUsagePurpose.MemorySearch)), Assert.Single(counter.Seen));
    }

    [Fact]
    public async Task WithoutAnOutboxAFailedRowIsCountedAsLost()
    {
        var store = new FlakyStore(new InMemoryEmbeddingUsageStore(), failures: -1);
        using var counter = new FailureCounter();
        var writer = new UsageLedgerWriter(store, new UsageLedgerOptions { WriteRetries = 0, RetryBaseDelayMs = 10 });

        await writer.WriteAsync(Row(EmbeddingUsagePurpose.RagSearch), Token);

        Assert.Equal(("lost", nameof(EmbeddingUsagePurpose.RagSearch)), Assert.Single(counter.Seen));
    }

    [Fact]
    public async Task ARestartReplaysWhatTheEarlierProcessParked()
    {
        var inner = new InMemoryEmbeddingUsageStore();
        var down = new FlakyStore(inner, failures: -1);
        await new UsageLedgerWriter(down, _options, Outbox()).WriteAsync(Row(), Token);

        // A new process: a new outbox object over the same folder, and a replay service that starts with the host.
        var restarted = new UsageLedgerOutboxReplayService(Outbox(), _options, inner);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        await restarted.StartAsync(cts.Token);
        for (var i = 0; i < 100 && (await inner.ListAsync(Tenant, cancellationToken: Token)).Count == 0; i++)
            await Task.Delay(20, Token);
        await restarted.StopAsync(Token);

        Assert.Single(await inner.ListAsync(Tenant, cancellationToken: Token));
    }

    [Fact]
    public async Task EachInstanceUsesItsOwnFolderAndOnlyOldOrphansAreReplayedUnderTheLease()
    {
        var inner = new InMemoryEmbeddingUsageStore();
        var other = Outbox("pod-b");
        var mine = Outbox("pod-a");
        Assert.True(other.TryPark(Row()));
        Assert.True(mine.TryPark(Row()));
        Assert.NotEqual(other.InstanceDirectory, mine.InstanceDirectory);
        var locks = new SingleHolderLocks();
        var replay = new UsageLedgerOutboxReplayService(mine, _options, inner, locks);

        // The other pod's file is too young: it may still be about to replay it itself.
        Assert.Equal(1, await replay.ReplayAsync(Token));
        Assert.Single(other.ListOwn());

        // Once it is old, this pod takes it over, holding the lease.
        File.SetLastWriteTimeUtc(other.ListOwn()[0], DateTime.UtcNow.AddMinutes(-10));
        Assert.Equal(1, await replay.ReplayAsync(Token));
        Assert.Empty(other.ListOwn());
        Assert.Equal(UsageLedgerOutboxReplayService.OrphanLeaseKey, locks.LastKey);
        Assert.Equal(2, (await inner.ListAsync(Tenant, cancellationToken: Token)).Count);

        // When another instance holds the lease, the orphans wait.
        var third = Outbox("pod-c");
        Assert.True(third.TryPark(Row()));
        File.SetLastWriteTimeUtc(third.ListOwn()[0], DateTime.UtcNow.AddMinutes(-10));
        locks.Busy = true;
        Assert.Equal(0, await replay.ReplayAsync(Token));
        Assert.Single(third.ListOwn());
    }

    [Fact]
    public async Task ACancelledCallerStillGetsItsRowParkedBeforeTheCancellationIsPassedOn()
    {
        var store = new FlakyStore(new InMemoryEmbeddingUsageStore(), failures: -1);
        var outbox = Outbox();
        var writer = new UsageLedgerWriter(store, new UsageLedgerOptions { WriteRetries = 3, RetryBaseDelayMs = 5000 }, outbox);
        using var cts = new CancellationTokenSource();
        cts.CancelAfter(100);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await writer.WriteAsync(Row(), cts.Token));

        Assert.Single(outbox.ListOwn());
    }

    [Fact]
    public async Task AnUnreadableParkedFileIsSetAsideAndDoesNotBlockTheOthers()
    {
        var inner = new InMemoryEmbeddingUsageStore();
        var outbox = Outbox();
        Directory.CreateDirectory(outbox.InstanceDirectory);
        await File.WriteAllTextAsync(Path.Combine(outbox.InstanceDirectory, "00000000000000000-bad.json"), "{ not json", Token);
        Assert.True(outbox.TryPark(Row()));

        await new UsageLedgerOutboxReplayService(outbox, _options, inner).ReplayAsync(Token);

        Assert.Single(await inner.ListAsync(Tenant, cancellationToken: Token));
        Assert.Empty(outbox.ListOwn());
        Assert.Single(Directory.GetFiles(outbox.InstanceDirectory, "*.bad"));
    }

    [Fact]
    public void TheOptionsRejectAValueOutsideItsRangeWithTheKeyInTheMessage()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Billing:Ledger:WriteRetries"] = "11" })
            .Build();

        var error = Assert.Throws<InvalidOperationException>(() => UsageLedgerOptions.FromConfiguration(configuration));

        Assert.Contains("Billing:Ledger:WriteRetries", error.Message);
        Assert.Equal(3, UsageLedgerOptions.FromConfiguration(null).WriteRetries);
    }

    private sealed class SingleHolderLocks : IDistributedLockService
    {
        public bool Busy { get; set; }

        public string? LastKey { get; private set; }

        public Task<IDistributedLockHandle?> AcquireLockAsync(string resourceKey, TimeSpan? expiry = null, CancellationToken cancellationToken = default)
        {
            LastKey = resourceKey;
            return Task.FromResult<IDistributedLockHandle?>(Busy ? null : new Handle(resourceKey));
        }

        private sealed class Handle(string key) : IDistributedLockHandle
        {
            public string ResourceKey => key;

            public string OwnerToken => "owner";

            public TimeSpan Expiry => TimeSpan.FromMinutes(1);

            public Task<bool> RenewAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

            public Task ReleaseAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}

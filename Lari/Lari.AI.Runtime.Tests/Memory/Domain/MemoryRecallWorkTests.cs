using System.Diagnostics.Metrics;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Graph;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Runtime.Memory.Application;
using Lari.AI.Runtime.Memory.Graph;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Domain;

/// <summary>The work a memory recall does inside a turn: configuration, audit, graph reads, stale quotes and stage timing.</summary>
public sealed class MemoryRecallWorkTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class CountingResolver : IMemoryConfigResolver
    {
        public int Calls { get; private set; }

        public ValueTask<MemoryConfig> ResolveAsync(string tenantId, AgentId? agentId = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            return ValueTask.FromResult(MemoryConfig.CreateDefault());
        }
    }

    private sealed class OneHitBackend : IMemoryBackend
    {
        public string BackendName => "one";

        public ModuleCategory? RequiredCategory => null;

        public Task SaveAsync(UserMemory memory, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IReadOnlyList<MemorySearchResult>> SearchAsync(
            string tenantId, string userId, string query, string? sessionId, int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<MemorySearchResult>>([]);

        public Task<bool> DeleteAsync(string tenantId, string userId, string memoryId, CancellationToken cancellationToken = default)
            => Task.FromResult(true);
    }

    [Fact]
    public async Task TheConfigurationIsResolvedOnceUntilTheCacheExpires()
    {
        var inner = new CountingResolver();
        var clock = new ManualClock();
        var cached = new CachingMemoryConfigResolver(inner, TimeSpan.FromSeconds(5), clock);

        await cached.ResolveAsync("t", cancellationToken: Ct);
        await cached.ResolveAsync("t", cancellationToken: Ct);
        Assert.Equal(1, inner.Calls);

        await cached.ResolveAsync("other", cancellationToken: Ct);
        Assert.Equal(2, inner.Calls);

        clock.Now += TimeSpan.FromSeconds(6);
        await cached.ResolveAsync("t", cancellationToken: Ct);
        Assert.Equal(3, inner.Calls);
    }

    [Fact]
    public async Task TheSearchAuditIsQueuedOnceTheWorkerRuns_AndFlushedEntriesAreInTheStore()
    {
        var audit = new InMemoryMemoryAuditStore();
        var queue = new MemorySearchAuditQueue(audit);
        var entry = new MemoryAuditEntry(Guid.CreateVersion7(), "t", "u", MemoryAuditAction.Search, "q", DateTimeOffset.UtcNow);
        Assert.False(queue.TryEnqueue(entry));

        await queue.StartAsync(Ct);
        var service = new CompositeMemoryService([new OneHitBackend()], auditStore: audit, searchAuditQueue: queue);
        await service.SearchAsync("t", "u", "where is my passport", cancellationToken: Ct);
        await queue.FlushAsync(Ct);

        Assert.Single(await audit.ListAsync("t", "u", 10, Ct), item => item.Action == MemoryAuditAction.Search);

        Assert.True(queue.TryEnqueue(entry));
        await queue.StopAsync(Ct);

        Assert.Equal(2, (await audit.ListAsync("t", "u", 10, Ct)).Count);
        Assert.False(queue.TryEnqueue(entry));
    }

    [Fact]
    public async Task ASearchRecordsTheTimeOfItsStages()
    {
        var stages = new List<string>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, active) =>
            {
                if (instrument.Name == "lari.memory.recall.duration")
                {
                    active.EnableMeasurementEvents(instrument);
                }
            }
        };
        listener.SetMeasurementEventCallback<double>((_, _, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == "stage" && tag.Value is string stage)
                {
                    lock (stages)
                    {
                        stages.Add(stage);
                    }
                }
            }
        });
        listener.Start();
        var service = new CompositeMemoryService([new OneHitBackend()], configResolver: new CountingResolver());

        await service.SearchAsync("t", "u", "anything", cancellationToken: Ct);

        lock (stages)
        {
            Assert.Contains("config", stages);
            Assert.Contains("tiers", stages);
            Assert.Contains("rank", stages);
        }
    }

    [Fact]
    public async Task TheGraphRecallReadsOnlyTheMemoriesAroundTheNamedEntities()
    {
        var source = new Mock<IMemoryGraphRecordSource>(MockBehavior.Strict);
        source.Setup(s => s.ListEntityNamesAsync("t", "u", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new MemoryGraphEntityName("e1", ["Heron"])]);
        var explorer = new RecordBackedMemoryGraphExplorer(source.Object);

        var hits = await explorer.FindRelatedMemoriesAsync("t", "u", "nothing that is named", 5, Ct);

        Assert.Empty(hits);
        source.Verify(s => s.LoadUserAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AChangedMemoryNoLongerComesBackFromTheHistory()
    {
        var search = new FunctionResultContent("s1", """{"found":true,"memories":[{"memoryId":"m1","content":"server is heron-one"}]}""");
        var update = new FunctionResultContent("u1", """{"updated":true,"memoryId":"m1"}""");
        List<ChatMessage> messages =
        [
            new(ChatRole.Assistant, [new FunctionCallContent("s1", "search_memory")]),
            new(ChatRole.Tool, [search]),
            new(ChatRole.Assistant, [new FunctionCallContent("u1", "update_memory")]),
            new(ChatRole.Tool, [update])
        ];

        var replaced = await MemoryToolResultTombstone.ApplyAsync(messages, _ => ValueTask.FromResult(true), Ct);

        Assert.Equal(1, replaced);
        Assert.Equal(MemoryToolResultTombstone.ChangedPlaceholder, Assert.IsType<FunctionResultContent>(messages[1].Contents[0]).Result);
        Assert.Same(update, messages[3].Contents[0]);
    }
}

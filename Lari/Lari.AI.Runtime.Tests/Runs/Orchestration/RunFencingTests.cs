using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Shared.Concurrency;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Orchestration;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Lari.AI.Runtime.Tests.Runs.Orchestration;

/// <summary>
/// Run fencing end to end for two workers over shared in-memory stores: each worker is a complete orchestrator and runtime with
/// its own ownership registry (as two processes have), the lease is an epoch-issuing lock whose expiry the test controls, and the
/// recovery sweep reads a manual clock. The first worker is frozen inside its model call (its renewals are too far apart to
/// matter), the lease is taken over, and the first worker then comes back.
/// </summary>
public sealed class RunFencingTests
{
    private const string Tenant = "tenant-fencing";

    /// <summary>A lock service that issues increasing epochs per resource and lets the test expire a lease on demand.</summary>
    private sealed class EpochLockService : IDistributedLockService
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, (string Owner, bool Expired)> _leases = [];
        private readonly Dictionary<string, long> _epochs = [];

        public Task<IDistributedLockHandle?> AcquireLockAsync(string resourceKey, TimeSpan? expiry = null, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                if (_leases.TryGetValue(resourceKey, out var held) && !held.Expired)
                {
                    return Task.FromResult<IDistributedLockHandle?>(null);
                }

                var epoch = (_epochs.GetValueOrDefault(resourceKey)) + 1;
                _epochs[resourceKey] = epoch;
                var owner = Guid.NewGuid().ToString("N");
                _leases[resourceKey] = (owner, false);
                return Task.FromResult<IDistributedLockHandle?>(new Handle(this, resourceKey, owner, epoch));
            }
        }

        public void ExpireAll()
        {
            lock (_gate)
            {
                foreach (var key in _leases.Keys.ToList())
                {
                    _leases[key] = (_leases[key].Owner, true);
                }
            }
        }

        private bool Holds(string key, string owner)
        {
            lock (_gate)
            {
                return _leases.TryGetValue(key, out var lease) && lease.Owner == owner && !lease.Expired;
            }
        }

        private void Release(string key, string owner)
        {
            lock (_gate)
            {
                if (_leases.TryGetValue(key, out var lease) && lease.Owner == owner)
                {
                    _leases.Remove(key);
                }
            }
        }

        private sealed class Handle(EpochLockService owner, string key, string ownerToken, long epoch) : IDistributedLockHandle
        {
            public string ResourceKey => key;
            public string OwnerToken => ownerToken;
            public TimeSpan Expiry { get; } = TimeSpan.FromMinutes(5);
            public long FencingToken { get; } = epoch;

            public Task<bool> RenewAsync(CancellationToken cancellationToken = default) => Task.FromResult(owner.Holds(key, ownerToken));

            public Task ReleaseAsync(CancellationToken cancellationToken = default)
            {
                owner.Release(key, ownerToken);
                return Task.CompletedTask;
            }

            public void Dispose() => owner.Release(key, ownerToken);

            public ValueTask DisposeAsync()
            {
                owner.Release(key, ownerToken);
                return ValueTask.CompletedTask;
            }
        }
    }

    /// <summary>A model that waits for the test before it answers, so a worker can be held inside its model call.</summary>
    private sealed class GatedChatClient : IChatClient
    {
        private readonly TaskCompletionSource _arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly bool _gated;

        public GatedChatClient(bool gated) => _gated = gated;

        public Task Arrived => _arrived.Task;

        public void Release() => _release.TrySetResult();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (_gated)
            {
                _arrived.TrySetResult();
                await _release.Task.WaitAsync(cancellationToken);
            }

            yield return new ChatResponseUpdate { Contents = { new TextContent("the answer") } };
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("scripted", null, "scripted-model") : null;

        public void Dispose()
        {
        }
    }

    private sealed class ClockAt(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>The shared layer and one agent.</summary>
    private sealed class World
    {
        public InMemoryRunStore Runs { get; } = new();
        public InMemoryRunEventBus Bus { get; } = new();
        public InMemoryRunCheckpointStore Checkpoints { get; } = new();
        public EpochLockService Locks { get; } = new();
        public InMemoryAgentRegistry Registry { get; } = new();
        public AgentDefinition Agent { get; }

        public World() => Agent = Register();

        private AgentDefinition Register()
        {
            var agent = AgentDefinitions.CreateDefault("FencedAgent", "Desc", "System Prompt");
            Registry.Register(agent);
            return agent;
        }

        public async Task<AgentRunId> CreateRunAsync()
        {
            var id = AgentRunId.Create();
            await Runs.CreateAsync(
                new AgentRun(id, Agent.Id, Agent.VersionId, AgentRunState.Created, "go", Tenant, DateTimeOffset.UtcNow),
                CancellationToken.None);
            return id;
        }

        /// <summary>One worker: its own runtime and ownership registry over the shared stores.</summary>
        public (DistributedAgentRunOrchestrator Orchestrator, GatedChatClient Chat) Worker(bool gated, RunOwnershipRegistry? sharedRegistry = null)
        {
            var ownerships = sharedRegistry ?? new RunOwnershipRegistry();
            var chat = new GatedChatClient(gated);
            var runtime = new InMemoryAgentRuntime(
                agentRegistry: Registry,
                chatClientProvider: new DefaultChatClientProvider(chat),
                runStore: Runs,
                runEventBus: Bus,
                runOwnerships: ownerships);
            var orchestrator = new DistributedAgentRunOrchestrator(
                runtime,
                Runs,
                Locks,
                NullLogger<DistributedAgentRunOrchestrator>.Instance,
                renewalInterval: TimeSpan.FromHours(1),
                checkpointStore: Checkpoints,
                eventBus: Bus,
                ownerships: ownerships);
            return (orchestrator, chat);
        }

        public async Task<List<AgentRunEvent>> PublishedAsync(AgentRunId runId, CancellationToken token)
        {
            var events = new List<AgentRunEvent>();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(TimeSpan.FromMilliseconds(300));
            try
            {
                await foreach (var runEvent in Bus.SubscribeAsync(runId, 0, cts.Token))
                {
                    events.Add(runEvent);
                }
            }
            catch (OperationCanceledException)
            {
            }

            return events.OrderBy(e => e.Sequence).ToList();
        }
    }

    private static async Task<List<AgentRunEvent>> DrainAsync(IAsyncEnumerable<AgentRunEvent> events, CancellationToken token)
    {
        var list = new List<AgentRunEvent>();
        await foreach (var runEvent in events.WithCancellation(token))
        {
            list.Add(runEvent);
        }

        return list;
    }

    [Fact]
    public async Task A_worker_whose_lease_was_taken_over_cannot_publish_write_a_checkpoint_or_finish_the_run_and_stops()
    {
        var token = TestContext.Current.CancellationToken;
        var world = new World();
        var runId = await world.CreateRunAsync();
        var (workerA, chatA) = world.Worker(gated: true);
        var (workerB, _) = world.Worker(gated: false);

        var first = Task.Run(() => DrainAsync(workerA.ProcessRunAsync(runId, Tenant, token), token), token);
        await chatA.Arrived.WaitAsync(TimeSpan.FromSeconds(20), token);
        var beforeTakeover = await world.Checkpoints.GetAsync(runId, token);
        Assert.Equal(1, beforeTakeover!.FencingToken);

        // The lease expires and another worker is told to process the run: it takes the lease with the next epoch.
        world.Locks.ExpireAll();
        var second = await DrainAsync(workerB.ProcessRunAsync(runId, Tenant, token), token);
        Assert.Empty(second);
        var afterTakeover = await world.Checkpoints.GetAsync(runId, token);
        Assert.Equal(2, afterTakeover!.FencingToken);
        Assert.Equal(2, (await world.Runs.GetAsync(runId, Tenant, token))!.FencingToken);

        // The first worker comes back: its next write (the model's output) is refused and it stops.
        chatA.Release();
        await Assert.ThrowsAsync<RunLeaseLostException>(() => first);

        var published = await world.PublishedAsync(runId, token);
        Assert.Equal([AgentRunEventType.RunStarted], published.Select(e => e.Type).ToArray());
        var run = await world.Runs.GetAsync(runId, Tenant, token);
        Assert.Equal(AgentRunState.Running, run!.State);
        var checkpoint = await world.Checkpoints.GetAsync(runId, token);
        Assert.Equal(afterTakeover.LastSequence, checkpoint!.LastSequence);
        Assert.Equal(2, checkpoint.FencingToken);
    }

    [Fact]
    public async Task Two_processings_of_one_run_in_one_process_each_use_their_own_token()
    {
        var token = TestContext.Current.CancellationToken;
        var world = new World();
        var runId = await world.CreateRunAsync();
        // One registry for both workers: the second registration replaces the first for the run id, and its end removes it.
        var registry = new RunOwnershipRegistry();
        var (workerA, chatA) = world.Worker(gated: true, registry);
        var (workerB, _) = world.Worker(gated: false, registry);

        var first = Task.Run(() => DrainAsync(workerA.ProcessRunAsync(runId, Tenant, token), token), token);
        await chatA.Arrived.WaitAsync(TimeSpan.FromSeconds(20), token);
        world.Locks.ExpireAll();
        Assert.Empty(await DrainAsync(workerB.ProcessRunAsync(runId, Tenant, token), token));
        Assert.Null(registry.For(runId));

        chatA.Release();
        await Assert.ThrowsAsync<RunLeaseLostException>(() => first);

        Assert.Equal([AgentRunEventType.RunStarted], (await world.PublishedAsync(runId, token)).Select(e => e.Type).ToArray());
        Assert.Equal(AgentRunState.Running, (await world.Runs.GetAsync(runId, Tenant, token))!.State);
    }

    [Fact]
    public async Task Event_sequences_strictly_increase_across_a_recovery_takeover_and_the_old_worker_stays_out()
    {
        var token = TestContext.Current.CancellationToken;
        var world = new World();
        var runId = await world.CreateRunAsync();
        var (workerA, chatA) = world.Worker(gated: true);
        var first = Task.Run(() => DrainAsync(workerA.ProcessRunAsync(runId, Tenant, token), token), token);
        await chatA.Arrived.WaitAsync(TimeSpan.FromSeconds(20), token);

        // The lease expires and the recovery sweep (on a manual clock past the stale threshold) takes it with the next epoch.
        world.Locks.ExpireAll();
        var clock = new ClockAt(DateTimeOffset.UtcNow.AddMinutes(30));
        var recovery = new AbandonedRunRecoveryService(
            world.Runs, world.Locks, world.Bus, NullLogger<AbandonedRunRecoveryService>.Instance,
            staleAfter: TimeSpan.FromMinutes(5), timeProvider: clock);
        await recovery.RecoverAbandonedRunsAsync(token);
        var recovered = await world.Runs.GetAsync(runId, Tenant, token);
        Assert.Equal(AgentRunState.Failed, recovered!.State);
        Assert.Equal(2, recovered.FencingToken);

        chatA.Release();
        await Assert.ThrowsAsync<RunLeaseLostException>(() => first);

        var published = await world.PublishedAsync(runId, token);
        Assert.Equal([AgentRunEventType.RunStarted, AgentRunEventType.RunFailed], published.Select(e => e.Type).ToArray());
        Assert.Equal([1L, 2L], published.Select(e => e.Sequence).ToArray());
        Assert.Equal(AgentRunState.Failed, (await world.Runs.GetAsync(runId, Tenant, token))!.State);
    }

    [Fact]
    public async Task A_duplicate_dispatch_of_a_finished_run_publishes_nothing_and_keeps_the_checkpoint_sequence()
    {
        var token = TestContext.Current.CancellationToken;
        var world = new World();
        var runId = await world.CreateRunAsync();
        var (worker, _) = world.Worker(gated: false);
        var events = await DrainAsync(worker.ProcessRunAsync(runId, Tenant, token), token);
        Assert.Contains(events, e => e.Type == AgentRunEventType.RunCompleted);
        var before = await world.Checkpoints.GetAsync(runId, token);
        var publishedBefore = await world.PublishedAsync(runId, token);

        var (other, _) = world.Worker(gated: false);
        var duplicate = await DrainAsync(other.ProcessRunAsync(runId, Tenant, token), token);

        Assert.Empty(duplicate);
        var after = await world.Checkpoints.GetAsync(runId, token);
        Assert.Equal(before!.LastSequence, after!.LastSequence);
        Assert.Equal(before.LastEventType, after.LastEventType);
        Assert.True(after.FencingToken > before.FencingToken);
        Assert.Equal(publishedBefore.Count, (await world.PublishedAsync(runId, token)).Count);
        Assert.Equal(AgentRunState.Completed, (await world.Runs.GetAsync(runId, Tenant, token))!.State);
    }

    [Fact]
    public async Task A_worker_whose_first_checkpoint_write_is_refused_stops_before_the_model_runs()
    {
        var token = TestContext.Current.CancellationToken;
        var world = new World();
        var runId = await world.CreateRunAsync();
        // The checkpoint store already holds a newer worker's token for this run.
        await world.Checkpoints.TryUpsertAsync(
            new AgentRunCheckpoint(runId, AgentRunState.Running, 7, DateTimeOffset.UtcNow) { FencingToken = 9 }, token);
        var (worker, chat) = world.Worker(gated: false);

        await Assert.ThrowsAsync<RunLeaseLostException>(() => DrainAsync(worker.ProcessRunAsync(runId, Tenant, token), token));

        Assert.Empty(await world.PublishedAsync(runId, token));
        Assert.Equal(7, (await world.Checkpoints.GetAsync(runId, token))!.LastSequence);
        Assert.Equal(AgentRunState.Created, (await world.Runs.GetAsync(runId, Tenant, token))!.State);
        Assert.False(chat.Arrived.IsCompleted);
    }

    [Fact]
    public async Task A_worker_that_finds_a_newer_token_in_the_run_store_does_not_take_the_run()
    {
        var token = TestContext.Current.CancellationToken;
        var world = new World();
        var runId = await world.CreateRunAsync();
        await world.Runs.TryRecordHeartbeatAsync(runId, DateTimeOffset.UtcNow, 5, token);
        var (worker, _) = world.Worker(gated: false);

        var events = await DrainAsync(worker.ProcessRunAsync(runId, Tenant, token), token);

        Assert.Empty(events);
        Assert.Empty(await world.PublishedAsync(runId, token));
        Assert.Equal(AgentRunState.Created, (await world.Runs.GetAsync(runId, Tenant, token))!.State);
        // The lease was released: the next acquisition draws the next epoch, not a refusal.
        var handle = await world.Locks.AcquireLockAsync($"run_lock:{runId.Value}", cancellationToken: token);
        Assert.NotNull(handle);
        Assert.Equal(2, handle!.FencingToken);
    }

    [Fact]
    public async Task A_lock_service_that_issues_no_tokens_leaves_every_write_unfenced()
    {
        var token = TestContext.Current.CancellationToken;
        var world = new World();
        var runId = await world.CreateRunAsync();
        var ownerships = new RunOwnershipRegistry();
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: world.Registry,
            chatClientProvider: new DefaultChatClientProvider(new GatedChatClient(gated: false)),
            runStore: world.Runs,
            runEventBus: world.Bus,
            runOwnerships: ownerships);
        var orchestrator = new DistributedAgentRunOrchestrator(
            runtime, world.Runs, new Lari.AI.Runtime.Shared.Concurrency.NoOpDistributedLockService(),
            NullLogger<DistributedAgentRunOrchestrator>.Instance,
            checkpointStore: world.Checkpoints, eventBus: world.Bus, ownerships: ownerships);

        var events = await DrainAsync(orchestrator.ProcessRunAsync(runId, Tenant, token), token);

        Assert.Contains(events, e => e.Type == AgentRunEventType.RunCompleted);
        Assert.Equal(0, (await world.Checkpoints.GetAsync(runId, token))!.FencingToken);
        Assert.Equal(0, (await world.Runs.GetAsync(runId, Tenant, token))!.FencingToken);
    }
}

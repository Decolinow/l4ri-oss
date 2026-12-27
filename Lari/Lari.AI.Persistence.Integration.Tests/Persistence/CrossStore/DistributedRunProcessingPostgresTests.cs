using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Distribution.Redis.Locks;
using Lari.AI.Distribution.Redis.Runs;
using Lari.AI.Persistence.PostgreSql.Runs;
using Lari.AI.Runtime.Runs.Application;
using Lari.AI.Runtime.Runs.Orchestration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Npgsql;
using StackExchange.Redis;
using System.Collections.Concurrent;
using System.Diagnostics;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// The distributed run orchestrator over PostgreSQL (the run store that fences and heartbeats a run) and Redis (the lease): two nodes
/// racing for one run execute it once, a run whose lease expired is recovered, and a run whose owner process was killed is recovered
/// once its lease expires. It is the PostgreSQL arm of <see cref="DistributedRunProcessingTests"/> and the first proof of the distributed
/// orchestrator on PostgreSQL: <c>PostgresRunStore.TryRecordHeartbeatAsync</c> compares and writes the fencing token under
/// <c>SELECT ... FOR UPDATE</c>. It shares the run tables with the other PostgreSQL run tests (same collection), and needs Docker or a
/// reachable PostgreSQL and Redis; it is skipped otherwise.
/// </summary>
[Collection("PostgreSQL run tables")]
public sealed class DistributedRunProcessingPostgresTests : IAsyncLifetime
{
    private IConnectionMultiplexer? _redis;
    private NpgsqlDataSource? _postgres;

    public async ValueTask InitializeAsync()
    {
        _redis = await IntegrationInfrastructure.TryConnectRedisAsync();
        _postgres = await IntegrationInfrastructure.TryConnectPostgresAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_postgres is not null)
        {
            await _postgres.DisposeAsync();
        }

        if (_redis is not null)
        {
            await _redis.DisposeAsync();
        }
    }

    [Fact]
    public async Task ProcessRunAsync_CalledConcurrentlyByTwoNodesForTheSameRun_OnlyOneNodeExecutesIt()
    {
        var (redis, postgres) = RequireInfrastructure();
        var runStore = new PostgresRunStore(postgres);
        var run = CreateRun();
        await runStore.CreateAsync(run, TestContext.Current.CancellationToken);

        var runtimeA = new Mock<IAgentRuntime>();
        var runtimeB = new Mock<IAgentRuntime>();
        foreach (var runtime in new[] { runtimeA, runtimeB })
        {
            runtime
                .Setup(rt => rt.RunAsync(It.IsAny<AgentRunRequest>(), It.IsAny<CancellationToken>()))
                .Returns(SingleEvent(new AgentRunEvent(AgentRunEventType.RunCompleted, "done", DateTimeOffset.UtcNow)
                {
                    RunId = run.Id,
                    Sequence = 1
                }));
        }

        var orchestratorA = new DistributedAgentRunOrchestrator(
            runtimeA.Object, runStore, new RedisDistributedLockService(redis), NullLogger<DistributedAgentRunOrchestrator>.Instance);
        var orchestratorB = new DistributedAgentRunOrchestrator(
            runtimeB.Object, runStore, new RedisDistributedLockService(redis), NullLogger<DistributedAgentRunOrchestrator>.Instance);

        var results = await Task.WhenAll(
            orchestratorA.ProcessRunAsync(run.Id, "tenant-it", TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken).AsTask(),
            orchestratorB.ProcessRunAsync(run.Id, "tenant-it", TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken).AsTask());

        Assert.Single(results, events => events.Count > 0);
        var executed = runtimeA.Invocations.Count(i => i.Method.Name == nameof(IAgentRuntime.RunAsync))
            + runtimeB.Invocations.Count(i => i.Method.Name == nameof(IAgentRuntime.RunAsync));
        Assert.Equal(1, executed);
    }

    [Fact]
    public async Task RecoverAbandonedRunsAsync_WhenRedisLeaseExpires_FailsStalePostgresRunAndPublishesTerminalEvent()
    {
        var (redis, postgres) = RequireInfrastructure();
        var runStore = new PostgresRunStore(postgres);
        var run = CreateRun();
        var cancellationToken = TestContext.Current.CancellationToken;
        await runStore.CreateAsync(run, cancellationToken);
        await runStore.UpdateStateAsync(run.Id, AgentRunState.Queued, cancellationToken);
        await runStore.UpdateStateAsync(run.Id, AgentRunState.Running, cancellationToken);
        await runStore.RecordHeartbeatAsync(run.Id, DateTimeOffset.UtcNow.AddMinutes(-10), cancellationToken);

        var activeLease = await new RedisDistributedLockService(redis).AcquireLockAsync(
            $"run_lock:{run.Id.Value}", TimeSpan.FromMinutes(2), cancellationToken);
        Assert.NotNull(activeLease);

        var eventBus = new RedisRunEventBus(redis);
        var recoveryService = new AbandonedRunRecoveryService(
            runStore,
            new RedisDistributedLockService(redis),
            eventBus,
            NullLogger<AbandonedRunRecoveryService>.Instance,
            pollInterval: TimeSpan.FromMilliseconds(20),
            staleAfter: TimeSpan.FromMinutes(5));

        try
        {
            // A stale heartbeat is not enough to recover the run while another node still owns its lease.
            await recoveryService.RecoverAbandonedRunsAsync(cancellationToken);
            Assert.Equal(AgentRunState.Running, (await runStore.GetAsync(run.Id, run.TenantId, cancellationToken))!.State);

            var leaseKey = (RedisKey)$"lari:lock:run_lock:{run.Id.Value}";
            Assert.True(await redis.GetDatabase().KeyExpireAsync(leaseKey, TimeSpan.FromMilliseconds(500)));
            var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
            while (await redis.GetDatabase().KeyExistsAsync(leaseKey) && DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken);
            }

            await recoveryService.RecoverAbandonedRunsAsync(cancellationToken);

            var recovered = await runStore.GetAsync(run.Id, run.TenantId, cancellationToken);
            Assert.Equal(AgentRunState.Failed, recovered!.State);
            Assert.Contains("interrupted", recovered.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(1, await eventBus.GetLastSequenceAsync(run.Id, cancellationToken));
        }
        finally
        {
            await activeLease.DisposeAsync();
            await redis.GetDatabase().KeyDeleteAsync($"lari:run:events:{run.Id}");
        }
    }

    [Fact]
    public async Task RecoveryWorker_WhenOwnerProcessIsKilled_RecoversRunAndPublishesOneTerminalEvent()
    {
        var (redis, postgres) = RequireInfrastructure();
        var runStore = new PostgresRunStore(postgres);
        var run = CreateRun();
        var cancellationToken = TestContext.Current.CancellationToken;
        await runStore.CreateAsync(run, cancellationToken);

        var redisDatabase = redis.GetDatabase();
        var leaseKey = (RedisKey)$"lari:lock:run_lock:{run.Id.Value}";
        var eventStreamKey = (RedisKey)$"lari:run:events:{run.Id}";
        await redisDatabase.KeyDeleteAsync(leaseKey);
        await redisDatabase.KeyDeleteAsync(eventStreamKey);

        var outputLines = new ConcurrentQueue<string>();
        var errorLines = new ConcurrentQueue<string>();
        var ownerRuntimeBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ownerProcess = CreateOwnerProcess(run, outputLines, errorLines, ownerRuntimeBlocked);
        var ownerProcessStarted = false;
        AbandonedRunRecoveryService? recoveryService = null;
        var recoveryServiceStarted = false;

        try
        {
            ownerProcessStarted = ownerProcess.Start();
            Assert.True(ownerProcessStarted, "The distributed-run owner process did not start.");
            ownerProcess.BeginOutputReadLine();
            ownerProcess.BeginErrorReadLine();

            try
            {
                await ownerRuntimeBlocked.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
            }
            catch (TimeoutException exception)
            {
                throw new TimeoutException(
                    "The owner process did not remain inside the blocking runtime. " +
                    $"Exited={ownerProcess.HasExited}; stdout=[{string.Join(" | ", outputLines)}]; stderr=[{string.Join(" | ", errorLines)}].",
                    exception);
            }

            Assert.False(ownerProcess.HasExited, "The owner process exited instead of remaining inside the runtime.");
            Assert.True(await redisDatabase.KeyExistsAsync(leaseKey), "The owner process must hold its Redis lease before recovery starts.");

            await runStore.UpdateStateAsync(run.Id, AgentRunState.Queued, cancellationToken, expectedFrom: AgentRunState.Created);
            await runStore.UpdateStateAsync(run.Id, AgentRunState.Running, cancellationToken, expectedFrom: AgentRunState.Queued);
            await runStore.RecordHeartbeatAsync(run.Id, DateTimeOffset.UtcNow.AddMinutes(-10), cancellationToken);

            var eventBus = new RedisRunEventBus(redis);
            recoveryService = new AbandonedRunRecoveryService(
                runStore,
                new RedisDistributedLockService(redis),
                eventBus,
                NullLogger<AbandonedRunRecoveryService>.Instance,
                pollInterval: TimeSpan.FromMilliseconds(20),
                staleAfter: TimeSpan.FromMilliseconds(40));
            await recoveryService.StartAsync(cancellationToken);
            recoveryServiceStarted = true;

            // The real process is alive and owns the lease: the survivor must not recover the run while that owner can still execute it.
            await Task.Delay(TimeSpan.FromMilliseconds(150), cancellationToken);
            Assert.Equal(AgentRunState.Running, (await runStore.GetAsync(run.Id, run.TenantId, cancellationToken))!.State);
            Assert.Equal(0, await eventBus.GetLastSequenceAsync(run.Id, cancellationToken));

            ownerProcess.Kill(entireProcessTree: true);
            await ownerProcess.WaitForExitAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            Assert.True(await redisDatabase.KeyExistsAsync(leaseKey), "Killing the owner must leave its Redis key until the lease expires.");

            // Production uses a five-minute lease; shorten only the orphaned key so the test stays fast while still needing the TTL.
            Assert.True(await redisDatabase.KeyExpireAsync(leaseKey, TimeSpan.FromMilliseconds(500)));

            var recoveryDeadline = DateTimeOffset.UtcNow.AddSeconds(10);
            AgentRun? recovered = null;
            var terminalSequence = 0L;
            while (DateTimeOffset.UtcNow < recoveryDeadline)
            {
                recovered = await runStore.GetAsync(run.Id, run.TenantId, cancellationToken);
                terminalSequence = await eventBus.GetLastSequenceAsync(run.Id, cancellationToken);
                if (recovered?.State == AgentRunState.Failed && terminalSequence == 1)
                {
                    break;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(25), cancellationToken);
            }

            Assert.NotNull(recovered);
            Assert.Equal(AgentRunState.Failed, recovered!.State);
            Assert.Contains("interrupted", recovered.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(1, terminalSequence);

            using var eventTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            eventTimeout.CancelAfter(TimeSpan.FromSeconds(5));
            AgentRunEvent? failureEvent = null;
            await foreach (var runEvent in eventBus.SubscribeAsync(run.Id, cancellationToken: eventTimeout.Token))
            {
                failureEvent = runEvent;
                break;
            }

            Assert.NotNull(failureEvent);
            Assert.Equal(AgentRunEventType.RunFailed, failureEvent.Type);
            Assert.Equal(run.Id, failureEvent.RunId);
            Assert.Equal(1, failureEvent.Sequence);
        }
        finally
        {
            try
            {
                if (recoveryService is not null && recoveryServiceStarted)
                {
                    using var stopDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    await recoveryService.StopAsync(stopDeadline.Token);
                }
            }
            finally
            {
                if (ownerProcessStarted && !ownerProcess.HasExited)
                {
                    try
                    {
                        ownerProcess.Kill(entireProcessTree: true);
                    }
                    catch (InvalidOperationException)
                    {
                        // The child may have exited between the check and Kill.
                    }

                    ownerProcess.WaitForExit(10_000);
                }

                await redisDatabase.KeyDeleteAsync(leaseKey);
                await redisDatabase.KeyDeleteAsync(eventStreamKey);
                ownerProcess.Dispose();
            }
        }
    }

    private static Process CreateOwnerProcess(
        AgentRun run,
        ConcurrentQueue<string> outputLines,
        ConcurrentQueue<string> errorLines,
        TaskCompletionSource ownerRuntimeBlocked)
    {
        var processHostAssembly = Path.Combine(
            AppContext.BaseDirectory,
            "RecoveryProcessHost",
            "Lari.AI.Persistence.Integration.ProcessHost.dll");
        Assert.True(File.Exists(processHostAssembly), $"Recovery process host was not copied to '{processHostAssembly}'.");

        var startInfo = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add(processHostAssembly);
        startInfo.ArgumentList.Add("owner-postgres");
        startInfo.Environment["LARI_TEST_POSTGRES"] = IntegrationInfrastructure.PostgresConnectionString;
        startInfo.Environment["LARI_TEST_REDIS"] = IntegrationInfrastructure.RedisConnection;
        startInfo.Environment["LARI_RECOVERY_HOST_RUN_ID"] = run.Id.Value.ToString("D");
        startInfo.Environment["LARI_RECOVERY_HOST_TENANT_ID"] = run.TenantId;

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, eventArgs) =>
        {
            if (eventArgs.Data is not { } line)
            {
                return;
            }

            outputLines.Enqueue(line);
            if (string.Equals(line, "OWNER_RUNTIME_BLOCKING", StringComparison.Ordinal))
            {
                ownerRuntimeBlocked.TrySetResult();
            }
        };
        process.ErrorDataReceived += (_, eventArgs) =>
        {
            if (eventArgs.Data is { } line)
            {
                errorLines.Enqueue(line);
            }
        };
        return process;
    }

    private (IConnectionMultiplexer Redis, NpgsqlDataSource Postgres) RequireInfrastructure()
    {
        if (_redis is null || _postgres is null)
        {
            Assert.Skip(
                $"Redis at {IntegrationInfrastructure.RedisEndpointForDiagnostics} and/or PostgreSQL at " +
                $"{IntegrationInfrastructure.PostgresEndpointForDiagnostics} are not reachable.");
        }

        return (_redis, _postgres);
    }

    private static AgentRun CreateRun()
    {
        var agent = AgentDefinitions.CreateDefault("agent", "description");
        return new AgentRun(
            AgentRunId.Create(),
            agent.Id,
            agent.VersionId,
            AgentRunState.Created,
            "input",
            "tenant-it",
            DateTimeOffset.UtcNow)
        {
            UserId = "user-it"
        };
    }

    private static async IAsyncEnumerable<AgentRunEvent> SingleEvent(AgentRunEvent runEvent)
    {
        yield return runEvent;
        await Task.Yield();
    }
}

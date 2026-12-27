using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Persistence.MongoDB.Runs;
using Lari.AI.Distribution.Redis.Locks;
using Lari.AI.Distribution.Redis.Runs;
using Lari.AI.Runtime.Runs.Application;
using Lari.AI.Runtime.Runs.Orchestration;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Driver;
using Moq;
using StackExchange.Redis;
using System.Collections.Concurrent;
using System.Diagnostics;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// Runs <see cref="DistributedAgentRunOrchestrator"/> against real Redis
/// (lease/lock) and real MongoDB (run store/checkpoint store) instead of the
/// mocks used in <c>Lari.AI.Runtime.Tests</c>, simulating two cooperating
/// API/runtime nodes racing to process the same run. This is the multi-node
/// lease-contention and crash-recovery behavior S1.5 targets: it can only be
/// observed against real infrastructure, since a mocked lock/store cannot
/// exhibit genuine cross-process contention or TTL-based lease expiry.
/// </summary>
public sealed class DistributedRunProcessingTests : IAsyncLifetime
{
    private IConnectionMultiplexer? _redis;
    private IMongoDatabase? _database;

    public async ValueTask InitializeAsync()
    {
        _redis = await IntegrationInfrastructure.TryConnectRedisAsync();
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_distributed_runs"));
    }

    public async ValueTask DisposeAsync()
    {
        if (_database is not null)
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(_database);
        }

        if (_redis is not null)
        {
            await _redis.DisposeAsync();
        }
    }

    [Fact]
    public async Task ProcessRunAsync_CalledConcurrentlyByTwoNodesForTheSameRun_OnlyOneNodeExecutesIt()
    {
        var (redis, database) = RequireInfrastructure();
        var lockServiceA = new RedisDistributedLockService(redis);
        var lockServiceB = new RedisDistributedLockService(redis);
        var runStore = new MongoRunStore(database);
        var checkpointStore = new MongoRunCheckpointStore(database);
        if (!await IntegrationInfrastructure.TryRunMongoMigrationAsync(
                () => runStore.MigrateAsync(TestContext.Current.CancellationToken)) ||
            !await IntegrationInfrastructure.TryRunMongoMigrationAsync(
                () => checkpointStore.MigrateAsync(TestContext.Current.CancellationToken)))
        {
            Assert.Skip($"MongoDB at {IntegrationInfrastructure.MongoEndpointForDiagnostics} became unavailable during migration.");
        }

        var run = CreateRun();
        await runStore.CreateAsync(run, TestContext.Current.CancellationToken);

        var runtimeA = new Mock<IAgentRuntime>();
        var runtimeB = new Mock<IAgentRuntime>();
        runtimeA
            .Setup(rt => rt.RunAsync(It.IsAny<AgentRunRequest>(), It.IsAny<CancellationToken>()))
            .Returns(SingleEvent(new AgentRunEvent(AgentRunEventType.RunCompleted, "done", DateTimeOffset.UtcNow)
            {
                RunId = run.Id,
                Sequence = 1
            }));
        runtimeB
            .Setup(rt => rt.RunAsync(It.IsAny<AgentRunRequest>(), It.IsAny<CancellationToken>()))
            .Returns(SingleEvent(new AgentRunEvent(AgentRunEventType.RunCompleted, "done", DateTimeOffset.UtcNow)
            {
                RunId = run.Id,
                Sequence = 1
            }));

        var orchestratorA = new DistributedAgentRunOrchestrator(
            runtimeA.Object, runStore, lockServiceA, NullLogger<DistributedAgentRunOrchestrator>.Instance,
            checkpointStore: checkpointStore);
        var orchestratorB = new DistributedAgentRunOrchestrator(
            runtimeB.Object, runStore, lockServiceB, NullLogger<DistributedAgentRunOrchestrator>.Instance,
            checkpointStore: checkpointStore);

        var resultsTask = Task.WhenAll(
            orchestratorA.ProcessRunAsync(run.Id, "tenant-it", TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken).AsTask(),
            orchestratorB.ProcessRunAsync(run.Id, "tenant-it", TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken).AsTask());
        var results = await resultsTask;

        var nonEmptyResults = results.Where(events => events.Count > 0).ToArray();
        Assert.Single(nonEmptyResults);

        var checkpoint = await checkpointStore.GetAsync(run.Id, TestContext.Current.CancellationToken);
        Assert.NotNull(checkpoint);
        Assert.Equal(AgentRunState.Completed, checkpoint!.State);
    }

    [Fact]
    public async Task ProcessRunAsync_PersistsCheckpointsToMongoAsRuntimeEventsStream()
    {
        var (redis, database) = RequireInfrastructure();
        var lockService = new RedisDistributedLockService(redis);
        var runStore = new MongoRunStore(database);
        var checkpointStore = new MongoRunCheckpointStore(database);
        if (!await IntegrationInfrastructure.TryRunMongoMigrationAsync(
                () => runStore.MigrateAsync(TestContext.Current.CancellationToken)) ||
            !await IntegrationInfrastructure.TryRunMongoMigrationAsync(
                () => checkpointStore.MigrateAsync(TestContext.Current.CancellationToken)))
        {
            Assert.Skip($"MongoDB at {IntegrationInfrastructure.MongoEndpointForDiagnostics} became unavailable during migration.");
        }

        var run = CreateRun();
        await runStore.CreateAsync(run, TestContext.Current.CancellationToken);

        var runtime = new Mock<IAgentRuntime>();
        runtime
            .Setup(rt => rt.RunAsync(It.IsAny<AgentRunRequest>(), It.IsAny<CancellationToken>()))
            .Returns(MultipleEvents(run.Id));

        var orchestrator = new DistributedAgentRunOrchestrator(
            runtime.Object,
            runStore,
            lockService,
            NullLogger<DistributedAgentRunOrchestrator>.Instance,
            checkpointStore: checkpointStore);

        await orchestrator.ProcessRunAsync(run.Id, "tenant-it", TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        var checkpoint = await checkpointStore.GetAsync(run.Id, TestContext.Current.CancellationToken);
        Assert.NotNull(checkpoint);
        Assert.Equal(AgentRunState.Completed, checkpoint!.State);
        Assert.Equal(2, checkpoint.LastSequence);
        Assert.Equal(AgentRunEventType.RunCompleted, checkpoint.LastEventType);
    }

    [Fact]
    public async Task RecoverAbandonedRunsAsync_WhenRedisLeaseExpires_FailsStaleMongoRunAndPublishesTerminalEvent()
    {
        var (redis, database) = RequireInfrastructure();
        var runStore = new MongoRunStore(database);
        if (!await IntegrationInfrastructure.TryRunMongoMigrationAsync(
                () => runStore.MigrateAsync(TestContext.Current.CancellationToken)))
        {
            Assert.Skip($"MongoDB at {IntegrationInfrastructure.MongoEndpointForDiagnostics} became unavailable during migration.");
        }

        var run = CreateRun();
        var cancellationToken = TestContext.Current.CancellationToken;
        await runStore.CreateAsync(run, cancellationToken);
        await runStore.UpdateStateAsync(run.Id, AgentRunState.Queued, cancellationToken);
        await runStore.UpdateStateAsync(run.Id, AgentRunState.Running, cancellationToken);
        await runStore.RecordHeartbeatAsync(run.Id, DateTimeOffset.UtcNow.AddMinutes(-10), cancellationToken);

        var workerNodeLocks = new RedisDistributedLockService(redis);
        var recoveryNodeLocks = new RedisDistributedLockService(redis);
        var activeLease = await workerNodeLocks.AcquireLockAsync(
            $"run_lock:{run.Id.Value}",
            TimeSpan.FromMinutes(2),
            cancellationToken);
        Assert.NotNull(activeLease);

        var eventBus = new RedisRunEventBus(redis);
        var recoveryService = new AbandonedRunRecoveryService(
            runStore,
            recoveryNodeLocks,
            eventBus,
            NullLogger<AbandonedRunRecoveryService>.Instance,
            pollInterval: TimeSpan.FromMilliseconds(20),
            staleAfter: TimeSpan.FromMinutes(5));

        try
        {
            // A stale heartbeat is not enough to recover the run while another node still owns its lease.
            await recoveryService.RecoverAbandonedRunsAsync(cancellationToken);
            Assert.Equal(
                AgentRunState.Running,
                (await runStore.GetAsync(run.Id, run.TenantId, cancellationToken))!.State);
            Assert.Equal(0, await eventBus.GetLastSequenceAsync(run.Id, cancellationToken));

            // Let the simulated worker disappear without releasing its lease; Redis TTL is the authority.
            var leaseKey = (RedisKey)$"lari:lock:run_lock:{run.Id.Value}";
            Assert.True(await redis.GetDatabase().KeyExpireAsync(
                leaseKey,
                TimeSpan.FromMilliseconds(500)));
            var leaseExpiryDeadline = DateTimeOffset.UtcNow.AddSeconds(5);
            while (await redis.GetDatabase().KeyExistsAsync(leaseKey)
                && DateTimeOffset.UtcNow < leaseExpiryDeadline)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken);
            }

            Assert.False(
                await redis.GetDatabase().KeyExistsAsync(leaseKey),
                "The simulated worker lease should expire before recovery is attempted.");
            await recoveryService.RecoverAbandonedRunsAsync(cancellationToken);

            var recovered = await runStore.GetAsync(run.Id, run.TenantId, cancellationToken);
            Assert.NotNull(recovered);
            Assert.Equal(AgentRunState.Failed, recovered.State);
            Assert.Contains("interrupted", recovered.ErrorMessage!, StringComparison.OrdinalIgnoreCase);

            Assert.Equal(1, await eventBus.GetLastSequenceAsync(run.Id, cancellationToken));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            AgentRunEvent? failureEvent = null;
            await foreach (var runEvent in eventBus.SubscribeAsync(run.Id, cancellationToken: timeout.Token))
            {
                failureEvent = runEvent;
                break;
            }

            Assert.NotNull(failureEvent);
            Assert.Equal(AgentRunEventType.RunFailed, failureEvent.Type);
            Assert.Equal(run.Id, failureEvent.RunId);
            Assert.Equal(run.TenantId, failureEvent.TenantId);
            Assert.Equal(1, failureEvent.Sequence);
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
        var (redis, database) = RequireInfrastructure();
        var runStore = new MongoRunStore(database);
        var checkpointStore = new MongoRunCheckpointStore(database);
        if (!await IntegrationInfrastructure.TryRunMongoMigrationAsync(
                () => runStore.MigrateAsync(TestContext.Current.CancellationToken)) ||
            !await IntegrationInfrastructure.TryRunMongoMigrationAsync(
                () => checkpointStore.MigrateAsync(TestContext.Current.CancellationToken)))
        {
            Assert.Skip($"MongoDB at {IntegrationInfrastructure.MongoEndpointForDiagnostics} became unavailable during migration.");
        }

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
        var ownerProcess = CreateOwnerProcess(database.DatabaseNamespace.DatabaseName, run, outputLines, errorLines, ownerRuntimeBlocked);
        var ownerProcessStarted = false;
        AbandonedRunRecoveryService? recoveryService = null;
        var recoveryServiceStarted = false;

        try
        {
            ownerProcessStarted = ownerProcess.Start();
            Assert.True(ownerProcessStarted, "The distributed-run owner process did not start.");
            ownerProcess.BeginOutputReadLine();
            ownerProcess.BeginErrorReadLine();

            await WaitForOwnerRuntimeBlockedAsync(ownerRuntimeBlocked.Task, ownerProcess, outputLines, errorLines, cancellationToken);
            Assert.False(ownerProcess.HasExited, "The owner process exited instead of remaining inside the runtime.");
            Assert.Contains($"EVENT:{AgentRunEventType.RunStarted}", outputLines);
            Assert.True(await redisDatabase.KeyExistsAsync(leaseKey), "The owner process must hold its Redis lease before recovery starts.");

            await runStore.UpdateStateAsync(
                run.Id,
                AgentRunState.Queued,
                cancellationToken,
                expectedFrom: AgentRunState.Created);
            await runStore.UpdateStateAsync(
                run.Id,
                AgentRunState.Running,
                cancellationToken,
                expectedFrom: AgentRunState.Queued);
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

            // The real process is alive and owns the lease. The survivor's hosted worker must not
            // recover a stale heartbeat while that owner can still be executing.
            await Task.Delay(TimeSpan.FromMilliseconds(150), cancellationToken);
            Assert.Equal(
                AgentRunState.Running,
                (await runStore.GetAsync(run.Id, run.TenantId, cancellationToken))!.State);
            Assert.Equal(0, await eventBus.GetLastSequenceAsync(run.Id, cancellationToken));

            ownerProcess.Kill(entireProcessTree: true);
            await ownerProcess.WaitForExitAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            Assert.True(
                ownerProcess.ExitCode != 0,
                "The owner should exit abnormally because it was killed, without running graceful lease disposal.");
            Assert.True(await redisDatabase.KeyExistsAsync(leaseKey), "Killing the owner must leave its Redis key until the lease expires.");

            // Production uses a five-minute lease. Shorten only the orphaned key in this test so the
            // process-death path stays fast while still requiring Redis TTL expiry before recovery.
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
            Assert.Equal(run.TenantId, failureEvent.TenantId);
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
                try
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

                        Assert.True(ownerProcess.WaitForExit(10_000), "The killed owner process did not exit during cleanup.");
                    }
                }
                finally
                {
                    try
                    {
                        await redisDatabase.KeyDeleteAsync(leaseKey);
                    }
                    finally
                    {
                        try
                        {
                            await redisDatabase.KeyDeleteAsync(eventStreamKey);
                        }
                        finally
                        {
                            ownerProcess.Dispose();
                        }
                    }
                }
            }
        }
    }

    private static Process CreateOwnerProcess(
        string databaseName,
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
        startInfo.ArgumentList.Add("owner");
        startInfo.Environment["LARI_TEST_MONGO"] = IntegrationInfrastructure.MongoConnection;
        startInfo.Environment["LARI_TEST_REDIS"] = IntegrationInfrastructure.RedisConnection;
        startInfo.Environment["LARI_RECOVERY_HOST_DATABASE"] = databaseName;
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

    private static async Task WaitForOwnerRuntimeBlockedAsync(
        Task ownerRuntimeBlocked,
        Process ownerProcess,
        ConcurrentQueue<string> outputLines,
        ConcurrentQueue<string> errorLines,
        CancellationToken cancellationToken)
    {
        try
        {
            await ownerRuntimeBlocked.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
        }
        catch (TimeoutException exception)
        {
            throw new TimeoutException(
                "The owner process did not remain inside the blocking runtime. " +
                $"Exited={ownerProcess.HasExited}; stdout=[{string.Join(" | ", outputLines)}]; " +
                $"stderr=[{string.Join(" | ", errorLines)}].",
                exception);
        }
    }

    private (IConnectionMultiplexer Redis, IMongoDatabase Database) RequireInfrastructure()
    {
        if (_redis is null || _database is null)
        {
            Assert.Skip(
                $"Redis at {IntegrationInfrastructure.RedisEndpointForDiagnostics} and/or MongoDB at " +
                $"{IntegrationInfrastructure.MongoEndpointForDiagnostics} are not reachable.");
        }

        return (_redis, _database);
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

    private static async IAsyncEnumerable<AgentRunEvent> MultipleEvents(AgentRunId runId)
    {
        yield return new AgentRunEvent(AgentRunEventType.RunStarted, "started", DateTimeOffset.UtcNow)
        {
            RunId = runId,
            Sequence = 1
        };
        await Task.Yield();
        yield return new AgentRunEvent(AgentRunEventType.RunCompleted, "completed", DateTimeOffset.UtcNow)
        {
            RunId = runId,
            Sequence = 2
        };
    }
}

using System.Runtime.CompilerServices;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Persistence.MongoDB.Runs;
using Lari.AI.Persistence.MongoDB.Serialization;
using Lari.AI.Persistence.PostgreSql.Runs;
using Lari.AI.Distribution.Redis.Locks;
using Lari.AI.Distribution.Redis.Runs;
using Lari.AI.Runtime.Runs.Orchestration;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Driver;
using Npgsql;
using StackExchange.Redis;

internal static class Program
{
    private const string OwnerMode = "owner";
    private const string OwnerPostgresMode = "owner-postgres";

    public static async Task<int> Main(string[] args)
    {
        if (args.Length != 1
            || (!string.Equals(args[0], OwnerMode, StringComparison.Ordinal)
                && !string.Equals(args[0], OwnerPostgresMode, StringComparison.Ordinal)))
        {
            Console.Error.WriteLine("Expected the single argument 'owner' (MongoDB run store) or 'owner-postgres' (PostgreSQL run store).");
            return 2;
        }

        try
        {
            await RunOwnerAsync(usePostgres: string.Equals(args[0], OwnerPostgresMode, StringComparison.Ordinal));
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Recovery process host failed ({exception.GetType().Name}): {exception.Message}");
            return 1;
        }
    }

    private static async Task RunOwnerAsync(bool usePostgres)
    {
        var redisConnection = GetRequiredEnvironmentVariable("LARI_TEST_REDIS");
        var runId = new AgentRunId(Guid.Parse(GetRequiredEnvironmentVariable("LARI_RECOVERY_HOST_RUN_ID")));
        var tenantId = GetRequiredEnvironmentVariable("LARI_RECOVERY_HOST_TENANT_ID");

        // The run store the owner fences its run through: MongoDB (with its checkpoint store) or PostgreSQL.
        IRunStore runStore;
        IRunCheckpointStore? checkpointStore = null;
        MongoClient? mongoClient = null;
        NpgsqlDataSource? postgres = null;
        if (usePostgres)
        {
            postgres = NpgsqlDataSource.Create(GetRequiredEnvironmentVariable("LARI_TEST_POSTGRES"));
            runStore = new PostgresRunStore(postgres);
        }
        else
        {
            LariMongoSerialization.Configure();
            mongoClient = new MongoClient(GetRequiredEnvironmentVariable("LARI_TEST_MONGO"));
            var database = mongoClient.GetDatabase(GetRequiredEnvironmentVariable("LARI_RECOVERY_HOST_DATABASE"));
            runStore = new MongoRunStore(database);
            checkpointStore = new MongoRunCheckpointStore(database);
        }

        using var disposeMongo = mongoClient;
        await using var disposePostgres = postgres;

        var redisOptions = ConfigurationOptions.Parse(redisConnection);
        redisOptions.AbortOnConnectFail = false;
        redisOptions.ConnectTimeout = 5_000;
        await using var redis = await ConnectionMultiplexer.ConnectAsync(redisOptions);
        if (!redis.IsConnected)
        {
            throw new InvalidOperationException("The configured Redis endpoint is not connected.");
        }

        var orchestrator = new DistributedAgentRunOrchestrator(
            new BlockingAgentRuntime(),
            runStore,
            new RedisDistributedLockService(redis),
            NullLogger<DistributedAgentRunOrchestrator>.Instance,
            checkpointStore: checkpointStore,
            eventBus: new RedisRunEventBus(redis));

        await foreach (var runEvent in orchestrator.ProcessRunAsync(runId, tenantId))
        {
            Console.Out.WriteLine($"EVENT:{runEvent.Type}");
            Console.Out.Flush();
        }
    }

    private static string GetRequiredEnvironmentVariable(string name)
        => Environment.GetEnvironmentVariable(name)
            ?? throw new InvalidOperationException($"Required environment variable '{name}' was not provided.");

    private sealed class BlockingAgentRuntime : IAgentRuntime
    {
        public async IAsyncEnumerable<AgentRunEvent> RunAsync(
            AgentRunRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var runId = request.RunId
                ?? throw new InvalidOperationException("The test run did not include a run ID.");

            yield return new AgentRunEvent(
                AgentRunEventType.RunStarted,
                "process-owner-started",
                DateTimeOffset.UtcNow)
            {
                RunId = new AgentRunId(runId),
                TenantId = request.TenantId,
                Sequence = 1
            };

            Console.Out.WriteLine("OWNER_RUNTIME_BLOCKING");
            Console.Out.Flush();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }

        public IAsyncEnumerable<AgentRunEvent> ResumeAsync(
            AgentRunId runId,
            string tenantId,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException("This process fixture only starts fresh runs.");

        public Task ApproveToolAsync(
            AgentRunId runId,
            string tenantId,
            string toolCallId,
            string? decidedBy = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException("This process fixture does not handle tool approvals.");

        public Task RejectToolAsync(
            AgentRunId runId,
            string tenantId,
            string toolCallId,
            string? reason = null,
            string? decidedBy = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException("This process fixture does not handle tool approvals.");
    }
}

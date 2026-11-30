using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// Two instances of the reference host in replicated mode (<c>Lari:Deployment:MultiReplica=true</c>) over one MongoDB and one Redis:
/// a run executes on host A and a subscriber on host B sees the same ordered events, live through the Redis run event bus (the same
/// <c>IRunEventBus.SubscribeAsync</c> the SignalR hub follows) and afterwards from the durable history that the feed observer wrote.
/// Needs MongoDB and Redis (Docker through <c>LARI_TEST_INFRA_MODE=testcontainers</c>, or <c>LARI_TEST_MONGO</c> and
/// <c>LARI_TEST_REDIS</c>); skipped otherwise.
/// </summary>
public sealed class CoreApiRedisBusJourneyTests
{
    private const string Password = "Valid-password-42!";
    private const string EncryptionKey = "redis-bus-journey-key-with-more-than-thirty-two-characters";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed class ReplicaFactory(string mongo, string database, string redis, string workspace) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("LARI_ENCRYPTION_KEY", EncryptionKey);
            builder.UseSetting("Frontend:BaseUrl", string.Empty);
            builder.UseSetting("Agent:WorkingDirectory", Path.Combine(Path.GetTempPath(), "l4ri-redis-bus-journey"));
            builder.UseSetting("Agent:WorkspaceDirectory", workspace);
            builder.UseSetting("Authentication:TenantBootstrapAllowlist", "default");
            builder.UseSetting("DefaultAgent:ChatClientName", "local-echo");
            builder.UseSetting("DefaultAgent:ModelId", "local-echo-1");
            builder.UseSetting("ConnectionStrings:Mongo", mongo);
            builder.UseSetting("ConnectionStrings:Redis", redis);
            builder.UseSetting("Lari:Persistence:Provider", "mongodb");
            builder.UseSetting("Lari:Persistence:Mongo:Database", database);
            builder.UseSetting("Lari:Persistence:Mongo:Required", "true");
            builder.UseSetting("Lari:Deployment:MultiReplica", "true");
        }
    }

    [Fact]
    public async Task RunOnHostA_IsSeenInTheSameOrderOnHostB_LiveAndFromTheHistory()
    {
        var ct = TestContext.Current.CancellationToken;
        if (!IntegrationInfrastructure.IsMongoConfigured || !IntegrationInfrastructure.IsRedisConfigured)
        {
            Assert.Skip("MongoDB and Redis are needed (LARI_TEST_INFRA_MODE=testcontainers, or LARI_TEST_MONGO and LARI_TEST_REDIS).");
        }

        var mongo = IntegrationInfrastructure.MongoConnection;
        var redis = IntegrationInfrastructure.RedisConnection;
        var database = IntegrationInfrastructure.UniqueDatabaseName("lari_it_api_redis_bus");
        var workspace = Path.Combine(Path.GetTempPath(), "l4ri-redis-bus-workspace-" + Guid.NewGuid().ToString("N"));
        var userName = "admin" + Guid.NewGuid().ToString("N")[..12];

        try
        {
            await using var hostA = new ReplicaFactory(mongo, database, redis, workspace);
            await using var hostB = new ReplicaFactory(mongo, database, redis, workspace);
            using var clientA = hostA.CreateClient();
            using var clientB = hostB.CreateClient();

            using var bootstrap = await clientA.PostAsJsonAsync(
                "/api/auth/bootstrap",
                new { tenantId = "default", userName, email = $"{userName}@example.test", displayName = userName, password = Password },
                ct);
            bootstrap.EnsureSuccessStatusCode();
            using var login = await clientA.PostAsJsonAsync(
                "/api/auth/login", new { tenantId = "default", identifier = userName, password = Password }, ct);
            login.EnsureSuccessStatusCode();
            var token = (await login.Content.ReadFromJsonAsync<LoginResult>(Json, ct))!.AccessToken;
            clientA.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            // The session lives in MongoDB, so the token issued by host A is valid on host B.
            clientB.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using var modules = await clientA.PutAsJsonAsync("/api/admin/modules/local-echo", new { isEnabled = true }, ct);
            modules.EnsureSuccessStatusCode();
            using var createAgent = await clientA.PostAsJsonAsync("/api/admin/agents", new
            {
                name = "bus-journey-" + Guid.NewGuid().ToString("N")[..8],
                description = "Redis bus journey agent",
                systemPrompt = "You answer with an echo.",
                chatClientName = "local-echo",
                modelId = "local-echo-1",
                temperature = 0.5,
                topP = 1.0,
                topK = 40,
                maxOutputTokens = 256,
                isEnabled = true,
                toolNames = Array.Empty<string>(),
                knowledgeBases = Array.Empty<string>(),
                tags = new[] { "redis-bus-journey" }
            }, ct);
            Assert.Equal(System.Net.HttpStatusCode.Created, createAgent.StatusCode);
            Guid agentId;
            using (var created = JsonDocument.Parse(await createAgent.Content.ReadAsStringAsync(ct)))
            {
                agentId = created.RootElement.GetProperty("id").GetGuid();
            }

            using var run = await clientA.PostAsJsonAsync("/api/lari/runs", new { agentId, input = "hello from replica a" }, ct);
            run.EnsureSuccessStatusCode();
            Guid runId;
            using (var runJson = JsonDocument.Parse(await run.Content.ReadAsStringAsync(ct)))
            {
                runId = runJson.RootElement.GetProperty("runId").GetGuid();
            }

            // Host B follows the run through the bus: the live tail of the Redis stream (replayed from the start, as the hub does for
            // the part the history does not hold yet).
            var bus = hostB.Services.GetRequiredService<IRunEventBus>();
            var live = new List<AgentRunEvent>();
            using var window = CancellationTokenSource.CreateLinkedTokenSource(ct);
            window.CancelAfter(TimeSpan.FromSeconds(60));
            await foreach (var runEvent in bus.SubscribeAsync(new AgentRunId(runId), 0, window.Token))
            {
                live.Add(runEvent);
                if (runEvent.Type is AgentRunEventType.RunCompleted or AgentRunEventType.RunFailed)
                {
                    break;
                }
            }

            Assert.Equal(AgentRunEventType.RunCompleted, live[^1].Type);
            var liveSequences = live.Select(e => e.Sequence).ToArray();
            Assert.Equal(liveSequences.OrderBy(s => s), liveSequences);
            Assert.Equal(liveSequences.Distinct().Count(), liveSequences.Length);

            // The durable history, read through host B: written by the feed observer (one reader per partition across both hosts).
            var historySequences = await WaitForHistoryAsync(clientB, runId, liveSequences.Length, ct);
            Assert.Equal(liveSequences, historySequences);
        }
        finally
        {
            using var mongoClient = new MongoClient(mongo);
            await mongoClient.DropDatabaseAsync(database, ct);
        }
    }

    private static async Task<long[]> WaitForHistoryAsync(HttpClient client, Guid runId, int expectedCount, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        while (true)
        {
            using var document = JsonDocument.Parse(await client.GetStringAsync($"/api/lari/runs/{runId}/events", timeout.Token));
            var sequences = document.RootElement.EnumerateArray().Select(e => e.GetProperty("sequence").GetInt64()).OrderBy(s => s).ToArray();
            if (sequences.Length >= expectedCount)
            {
                return sequences;
            }

            await Task.Delay(100, timeout.Token);
        }
    }

    private sealed record LoginResult(string AccessToken);
}

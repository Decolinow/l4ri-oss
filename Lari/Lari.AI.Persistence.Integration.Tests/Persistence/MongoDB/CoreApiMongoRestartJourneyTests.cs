using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using MongoDB.Driver;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// The reference host (<c>Lari.AI.Api</c>) against a real MongoDB: everything an administrator configures must survive a
/// restart of the host. The "restart" is a second host instance (new service provider, new process-local state) on the
/// same database and the same encryption key. Skipped when no MongoDB is reachable (see the project README).
/// </summary>
public sealed class CoreApiMongoRestartJourneyTests
{
    private const string Password = "Valid-password-42!";
    private const string EncryptionKey = "restart-journey-key-with-more-than-thirty-two-characters";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed class MongoApiFactory(string connectionString, string database) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("LARI_ENCRYPTION_KEY", EncryptionKey);
            builder.UseSetting("Frontend:BaseUrl", string.Empty);
            builder.UseSetting("Agent:WorkingDirectory", Path.Combine(Path.GetTempPath(), "l4ri-mongo-journey"));
            builder.UseSetting("Authentication:TenantBootstrapAllowlist", "default");
            builder.UseSetting("DefaultAgent:ChatClientName", "local-echo");
            builder.UseSetting("DefaultAgent:ModelId", "local-echo-1");
            builder.UseSetting("ConnectionStrings:Mongo", connectionString);
            builder.UseSetting("Lari:Persistence:Mongo:Database", database);
            builder.UseSetting("Lari:Persistence:Mongo:Required", "true");
        }
    }

    [Fact]
    public async Task AdministratorState_SurvivesARestartOfTheHost()
    {
        var ct = TestContext.Current.CancellationToken;
        var database = RequireMongo(out var connectionString);
        var userName = "admin" + Guid.NewGuid().ToString("N")[..12];
        var agentName = "durable-agent-" + Guid.NewGuid().ToString("N")[..8];
        var data = new RestartJourneyData();
        Guid agentId, sessionId, runId;
        string token;

        try
        {
            // First host: bootstrap the administrator and configure the installation.
            await using (var first = new MongoApiFactory(connectionString, database))
            {
                using var client = first.CreateClient();
                using var ready = await client.GetAsync("/health/ready", ct);
                Assert.Equal(HttpStatusCode.OK, ready.StatusCode);

                using var bootstrap = await client.PostAsJsonAsync(
                    "/api/auth/bootstrap",
                    new { tenantId = "default", userName, email = $"{userName}@example.test", displayName = userName, password = Password },
                    ct);
                bootstrap.EnsureSuccessStatusCode();
                token = await LoginAsync(client, userName, Password, ct);
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

                using var persistence = await client.GetAsync("/api/admin/modules/persistence", ct);
                using var persistenceJson = JsonDocument.Parse(await persistence.Content.ReadAsStringAsync(ct));
                Assert.Equal("mongodb", persistenceJson.RootElement.GetProperty("backend").GetString());
                Assert.True(persistenceJson.RootElement.GetProperty("isDurable").GetBoolean());

                await Expect(HttpStatusCode.OK, client.PutAsJsonAsync("/api/admin/modules/local-echo", new { isEnabled = true }, ct), ct);
                await Expect(HttpStatusCode.OK, client.PutAsJsonAsync("/api/admin/modules/openrouter", new { isEnabled = true }, ct), ct);
                await Expect(HttpStatusCode.NoContent, client.PutAsJsonAsync(
                    "/api/admin/modules/openrouter/parameters/Model", new { value = "vendor/durable-model" }, ct), ct);
                await Expect(HttpStatusCode.NoContent, client.PutAsJsonAsync(
                    "/api/admin/modules/openrouter/parameters/ApiKey", new { value = "sk-journey-provider-key" }, ct), ct);
                await Expect(HttpStatusCode.NoContent, client.PostAsJsonAsync(
                    "/api/admin/secrets", new { key = "journey-secret", value = "journey-secret-value" }, ct), ct);

                using var createAgent = await client.PostAsJsonAsync("/api/admin/agents", new
                {
                    name = agentName,
                    description = "Restart journey agent",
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
                    tags = new[] { "restart-journey" }
                }, ct);
                Assert.Equal(HttpStatusCode.Created, createAgent.StatusCode);
                using (var created = JsonDocument.Parse(await createAgent.Content.ReadAsStringAsync(ct)))
                {
                    agentId = created.RootElement.GetProperty("id").GetGuid();
                }

                using var createSession = await client.PostAsJsonAsync("/api/lari/sessions", new { title = "Durable chat" }, ct);
                Assert.Equal(HttpStatusCode.Created, createSession.StatusCode);
                using (var session = JsonDocument.Parse(await createSession.Content.ReadAsStringAsync(ct)))
                {
                    sessionId = session.RootElement.GetProperty("id").GetGuid();
                }

                using var run = await client.PostAsJsonAsync("/api/lari/runs", new { agentId, input = "durable hello" }, ct);
                Assert.Equal(HttpStatusCode.OK, run.StatusCode);
                using (var runJson = JsonDocument.Parse(await run.Content.ReadAsStringAsync(ct)))
                {
                    runId = runJson.RootElement.GetProperty("runId").GetGuid();
                }

                await WaitForRunEventAsync(client, runId, "RunCompleted", ct);

                // A background action waiting for approval (the claim and cap semantics are covered by the store contract).
                await data.SeedBackgroundActionAsync(first.Services, ct);
            }

            // Second host: same database, same key, nothing in memory.
            await using (var second = new MongoApiFactory(connectionString, database))
            {
                using var client = second.CreateClient();
                using var ready = await client.GetAsync("/health/ready", ct);
                Assert.Equal(HttpStatusCode.OK, ready.StatusCode);

                // The bearer token issued by the first host is an authentication session stored in MongoDB.
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
                using var me = await client.GetAsync("/api/admin/secrets", ct);
                Assert.Equal(HttpStatusCode.OK, me.StatusCode);
                // And the user itself is stored: a fresh login works.
                var freshToken = await LoginAsync(client, userName, Password, ct);
                Assert.False(string.IsNullOrWhiteSpace(freshToken));

                using var secrets = JsonDocument.Parse(await client.GetStringAsync("/api/admin/secrets", ct));
                Assert.Contains("journey-secret", secrets.RootElement.EnumerateArray().Select(item => item.GetString()));
                Assert.DoesNotContain("journey-secret-value", secrets.RootElement.GetRawText(), StringComparison.Ordinal);

                using var modules = JsonDocument.Parse(await client.GetStringAsync("/api/admin/modules", ct));
                Assert.True(ModuleNamed(modules, "local-echo").GetProperty("isEnabled").GetBoolean());
                Assert.True(ModuleNamed(modules, "openrouter").GetProperty("isEnabled").GetBoolean());
                var mongoModule = ModuleNamed(modules, "mongodb");
                Assert.True(mongoModule.GetProperty("isCore").GetBoolean());
                Assert.Equal("ConnectionStrings:Mongo", mongoModule.GetProperty("hostConfigurationKey").GetString());
                Assert.True(mongoModule.GetProperty("isEnabled").GetBoolean());
                Assert.Empty(mongoModule.GetProperty("missingRequiredParameters").EnumerateArray());
                var ragModule = ModuleNamed(modules, "mongodb-rag");
                Assert.True(ragModule.GetProperty("isCore").GetBoolean());
                Assert.Equal("ConnectionStrings:Mongo", ragModule.GetProperty("hostConfigurationKey").GetString());
                Assert.DoesNotContain(modules.RootElement.EnumerateArray(), module =>
                    module.GetProperty("name").GetString() == "redis");

                // Nothing on the Modules page or its parameter route carries the connection string or its password.
                var mongoParameters = await client.GetStringAsync("/api/admin/modules/mongodb/parameters", ct);
                Assert.DoesNotContain(connectionString, mongoParameters, StringComparison.Ordinal);
                Assert.DoesNotContain(connectionString, modules.RootElement.GetRawText(), StringComparison.Ordinal);

                using var parameters = JsonDocument.Parse(await client.GetStringAsync("/api/admin/modules/openrouter/parameters", ct));
                var model = parameters.RootElement.GetProperty("parameters").EnumerateArray()
                    .Single(parameter => parameter.GetProperty("name").GetString() == "Model");
                Assert.Equal("vendor/durable-model", model.GetProperty("value").GetString());
                var apiKey = parameters.RootElement.GetProperty("parameters").EnumerateArray()
                    .Single(parameter => parameter.GetProperty("name").GetString() == "ApiKey");
                Assert.Equal("****", apiKey.GetProperty("value").GetString());

                using var agents = JsonDocument.Parse(await client.GetStringAsync("/api/admin/agents", ct));
                Assert.Contains(agents.RootElement.EnumerateArray(), agent =>
                    agent.GetProperty("id").GetGuid() == agentId && agent.GetProperty("name").GetString() == agentName);

                using var sessions = JsonDocument.Parse(await client.GetStringAsync("/api/lari/sessions", ct));
                Assert.Contains(sessions.RootElement.EnumerateArray(), item => item.GetProperty("id").GetGuid() == sessionId);

                using var runs = JsonDocument.Parse(await client.GetStringAsync("/api/lari/runs", ct));
                var runItem = Assert.Single(runs.RootElement.GetProperty("items").EnumerateArray(),
                    item => item.GetProperty("runId").GetGuid() == runId);
                Assert.Equal("Completed", runItem.GetProperty("state").GetString());
                var events = await client.GetStringAsync($"/api/lari/runs/{runId}/events", ct);
                Assert.Contains("RunCompleted", events, StringComparison.Ordinal);
                Assert.Contains("OutputDeltaProduced", events, StringComparison.Ordinal);

                await data.AssertBackgroundActionAsync(second.Services, ct);
            }
        }
        finally
        {
            await DropAsync(connectionString, database);
        }
    }

    [Fact]
    public async Task RequiredMongoThatRejectsTheCredentials_StopsStartupWithoutEchoingThem()
    {
        RequireMongo(out var connectionString);
        var url = MongoUrl.Create(connectionString);
        var host = url.Server.ToString();
        const string secret = "wrong-pa55word-for-journey";
        var database = IntegrationInfrastructure.UniqueDatabaseName("lari_it_api_badauth");
        var bad = $"mongodb://nobody:{secret}@{host}/?authSource=admin&serverSelectionTimeoutMS=3000";

        await using var factory = new MongoApiFactory(bad, database);
        var error = await Record.ExceptionAsync(async () =>
        {
            using var client = factory.CreateClient();
            await client.GetAsync("/health/ready", TestContext.Current.CancellationToken);
        });

        Assert.NotNull(error);
        Assert.DoesNotContain(secret, error!.ToString(), StringComparison.Ordinal);
    }

    private static string RequireMongo(out string connectionString)
    {
        if (!IntegrationInfrastructure.IsMongoConfigured)
        {
            Assert.Skip("MongoDB is not configured (LARI_TEST_MONGO or LARI_TEST_INFRA_MODE=testcontainers).");
        }

        connectionString = IntegrationInfrastructure.MongoConnection;
        return IntegrationInfrastructure.UniqueDatabaseName("lari_it_api_journey");
    }

    private static async Task DropAsync(string connectionString, string database)
    {
        using var client = new MongoClient(connectionString);
        await client.DropDatabaseAsync(database);
    }

    private static async Task<string> LoginAsync(HttpClient client, string userName, string password, CancellationToken ct)
    {
        using var login = await client.PostAsJsonAsync(
            "/api/auth/login", new { tenantId = "default", identifier = userName, password }, ct);
        login.EnsureSuccessStatusCode();
        var payload = await login.Content.ReadFromJsonAsync<LoginResult>(Json, ct);
        return payload?.AccessToken ?? throw new InvalidOperationException("The login response had no access token.");
    }

    private static async Task Expect(HttpStatusCode expected, Task<HttpResponseMessage> request, CancellationToken ct)
    {
        using var response = await request;
        Assert.True(response.StatusCode == expected, $"Expected {expected} but got {response.StatusCode}: {await response.Content.ReadAsStringAsync(ct)}");
    }

    private static async Task WaitForRunEventAsync(HttpClient client, Guid runId, string eventType, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        while (true)
        {
            var events = await client.GetStringAsync($"/api/lari/runs/{runId}/events", timeout.Token);
            if (events.Contains(eventType, StringComparison.Ordinal) || events.Contains("RunFailed", StringComparison.Ordinal))
            {
                Assert.Contains(eventType, events, StringComparison.Ordinal);
                return;
            }

            await Task.Delay(100, timeout.Token);
        }
    }

    private static JsonElement ModuleNamed(JsonDocument modules, string name)
        => modules.RootElement.EnumerateArray().Single(module => module.GetProperty("name").GetString() == name);

    private sealed record LoginResult(string AccessToken);
}

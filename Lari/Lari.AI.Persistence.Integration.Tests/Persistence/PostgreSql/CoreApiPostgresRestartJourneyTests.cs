using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// The reference host (<c>Lari.AI.Api</c>) against a real PostgreSQL: everything an administrator configures, and every
/// area the runtime writes, must survive a restart of the host. The "restart" is a second host instance (new service
/// provider, new process-local state) on the same database and the same encryption key. The journey runs in a database of
/// its own, created and dropped by the test. Skipped when no PostgreSQL is reachable (see the project README).
/// </summary>
public sealed class CoreApiPostgresRestartJourneyTests
{
    private const string Password = "Valid-password-42!";
    private const string EncryptionKey = "restart-journey-key-with-more-than-thirty-two-characters";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed class PostgresApiFactory(string connectionString) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("LARI_ENCRYPTION_KEY", EncryptionKey);
            builder.UseSetting("Frontend:BaseUrl", string.Empty);
            builder.UseSetting("Agent:WorkingDirectory", Path.Combine(Path.GetTempPath(), "l4ri-postgres-journey"));
            builder.UseSetting("Authentication:TenantBootstrapAllowlist", "default");
            builder.UseSetting("DefaultAgent:ChatClientName", "local-echo");
            builder.UseSetting("DefaultAgent:ModelId", "local-echo-1");
            builder.UseSetting("Lari:Persistence:Provider", "postgresql");
            builder.UseSetting("ConnectionStrings:Postgres", connectionString);
        }
    }

    [Fact]
    public async Task AdministratorState_SurvivesARestartOfTheHost()
    {
        var ct = TestContext.Current.CancellationToken;
        if (!IntegrationInfrastructure.IsPostgresConfigured)
        {
            Assert.Skip("PostgreSQL is not configured (LARI_TEST_POSTGRES or LARI_TEST_INFRA_MODE=testcontainers).");
        }

        var databaseName = "lari_it_journey_" + Guid.NewGuid().ToString("N")[..12];
        var connectionString = await CreateDatabaseAsync(databaseName, ct);
        var userName = "admin" + Guid.NewGuid().ToString("N")[..12];
        var agentName = "durable-agent-" + Guid.NewGuid().ToString("N")[..8];
        var data = new RestartJourneyData();
        Guid agentId, sessionId, runId;
        string token;

        try
        {
            await using (var first = new PostgresApiFactory(connectionString))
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
                Assert.Equal("postgresql", persistenceJson.RootElement.GetProperty("backend").GetString());
                Assert.True(persistenceJson.RootElement.GetProperty("isDurable").GetBoolean());

                await Expect(HttpStatusCode.OK, client.PutAsJsonAsync("/api/admin/modules/local-echo", new { isEnabled = true }, ct), ct);
                await Expect(HttpStatusCode.OK, client.PutAsJsonAsync("/api/admin/modules/openrouter", new { isEnabled = true }, ct), ct);
                await Expect(HttpStatusCode.NoContent, client.PutAsJsonAsync(
                    "/api/admin/modules/openrouter/parameters/Model", new { value = "vendor/durable-model" }, ct), ct);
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

                // The areas without a convenient HTTP route are written through the stores of this host.
                await data.SeedAsync(first.Services, ct);
            }

            // Second host: same database, same key, nothing in memory.
            await using (var second = new PostgresApiFactory(connectionString))
            {
                using var client = second.CreateClient();
                using var ready = await client.GetAsync("/health/ready", ct);
                Assert.Equal(HttpStatusCode.OK, ready.StatusCode);

                // The bearer token issued by the first host is an authentication session stored in PostgreSQL.
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
                using var secretsResponse = await client.GetAsync("/api/admin/secrets", ct);
                Assert.Equal(HttpStatusCode.OK, secretsResponse.StatusCode);
                // And the user itself is stored: a fresh login works.
                Assert.False(string.IsNullOrWhiteSpace(await LoginAsync(client, userName, Password, ct)));

                using var secrets = JsonDocument.Parse(await client.GetStringAsync("/api/admin/secrets", ct));
                Assert.Contains("journey-secret", secrets.RootElement.EnumerateArray().Select(item => item.GetString()));
                Assert.DoesNotContain("journey-secret-value", secrets.RootElement.GetRawText(), StringComparison.Ordinal);

                using var modules = JsonDocument.Parse(await client.GetStringAsync("/api/admin/modules", ct));
                Assert.True(ModuleNamed(modules, "local-echo").GetProperty("isEnabled").GetBoolean());
                Assert.True(ModuleNamed(modules, "openrouter").GetProperty("isEnabled").GetBoolean());
                var postgresModule = ModuleNamed(modules, "postgresql");
                Assert.True(postgresModule.GetProperty("isCore").GetBoolean());
                Assert.DoesNotContain(connectionString, modules.RootElement.GetRawText(), StringComparison.Ordinal);

                using var parameters = JsonDocument.Parse(await client.GetStringAsync("/api/admin/modules/openrouter/parameters", ct));
                var model = parameters.RootElement.GetProperty("parameters").EnumerateArray()
                    .Single(parameter => parameter.GetProperty("name").GetString() == "Model");
                Assert.Equal("vendor/durable-model", model.GetProperty("value").GetString());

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

                await data.AssertAsync(second.Services, ct);

                // Nothing is left in memory on PostgreSQL.
                var coverage = Lari.AI.Runtime.Modules.Application.HostPersistence.DescribeCoverage(second.Services);
                Assert.Empty(coverage.InMemory);
            }
        }
        finally
        {
            await DropDatabaseAsync(databaseName);
        }
    }

    private static async Task<string> CreateDatabaseAsync(string databaseName, CancellationToken ct)
    {
        await using (var admin = new NpgsqlConnection(IntegrationInfrastructure.PostgresConnectionString))
        {
            await admin.OpenAsync(ct);
            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{databaseName}\"", admin);
            await create.ExecuteNonQueryAsync(ct);
        }

        return new NpgsqlConnectionStringBuilder(IntegrationInfrastructure.PostgresConnectionString) { Database = databaseName }.ConnectionString;
    }

    private static async Task DropDatabaseAsync(string databaseName)
    {
        NpgsqlConnection.ClearAllPools();
        await using var admin = new NpgsqlConnection(IntegrationInfrastructure.PostgresConnectionString);
        await admin.OpenAsync();
        await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{databaseName}\" WITH (FORCE)", admin);
        await drop.ExecuteNonQueryAsync();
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

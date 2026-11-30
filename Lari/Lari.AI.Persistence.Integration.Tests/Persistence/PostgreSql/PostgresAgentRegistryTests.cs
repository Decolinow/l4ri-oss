using Lari.AI.Core.Agents.Domain;
using Lari.AI.Persistence.PostgreSql.Agents;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>The agent registry on PostgreSQL: versions, tenant visibility with system-shared agents, listing the newest version, deletion scope.</summary>
public sealed class PostgresAgentRegistryTests : IAsyncLifetime
{
    private NpgsqlDataSource? _dataSource;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public async ValueTask InitializeAsync() => _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();

    public async ValueTask DisposeAsync()
    {
        if (_dataSource is null) return;
        await using var connection = await _dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("DROP TABLE IF EXISTS lari_agent_versions", connection);
        await command.ExecuteNonQueryAsync();
        await _dataSource.DisposeAsync();
    }

    private static AgentDefinition Agent(AgentId id, string tenant, string name, int minutes, AgentVersionId? version = null) => new()
    {
        Id = id,
        VersionId = version ?? AgentVersionId.Create(),
        Name = name,
        Description = "d",
        TenantId = tenant,
        CreatedAt = T0.AddMinutes(minutes),
        Tags = ["x"],
        DelegationTargets = [AgentId.Create()]
    };

    [Fact]
    public async Task Register_KeepsHookArgumentsAndCommandHooksAcrossARoundTrip()
    {
        if (_dataSource is null) return;
        var store = new PostgresAgentRegistry(_dataSource);
        var agent = AgentHookRoundTripTests.AgentWithHooks();
        await store.RegisterAsync(agent, Ct);

        AgentHookRoundTripTests.AssertRoundTrip(agent, await store.GetAsync(agent.Id, agent.TenantId, null, Ct));
    }

    [Fact]
    public async Task Register_KeepsTheResponseSchemaAndLoadsARecordWithoutIt()
    {
        if (_dataSource is null) return;
        var store = new PostgresAgentRegistry(_dataSource);
        var with = Agent(AgentId.Create(), "schema", "with", 1) with
        {
            ResponseSchema = new AgentResponseSchema("classification", """{"type":"object","required":["label"]}""", Strict: false)
        };
        var without = Agent(AgentId.Create(), "schema", "without", 2);
        await store.RegisterAsync(with, Ct);
        await store.RegisterAsync(without, Ct);

        var loaded = await store.GetAsync(with.Id, "schema", null, Ct);
        Assert.Equal("classification", loaded!.ResponseSchema!.Name);
        Assert.False(loaded.ResponseSchema.Strict);
        Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(
            System.Text.Json.Nodes.JsonNode.Parse(with.ResponseSchema!.SchemaJson),
            System.Text.Json.Nodes.JsonNode.Parse(loaded.ResponseSchema.SchemaJson)));
        Assert.Null((await store.GetAsync(without.Id, "schema", null, Ct))!.ResponseSchema);
    }

    [Fact]
    public async Task Register_KeepsReasoningAndDelegationMode()
    {
        if (_dataSource is null) return;
        var store = new PostgresAgentRegistry(_dataSource);
        var agent = Agent(AgentId.Create(), "reasoning", "thinker", 1) with
        {
            ReasoningEffort = Microsoft.Extensions.AI.ReasoningEffort.High,
            ReasoningOutput = Microsoft.Extensions.AI.ReasoningOutput.Summary,
            DelegationMode = AgentDelegationMode.FirstLevelAgents
        };
        await store.RegisterAsync(agent, Ct);

        var loaded = await store.GetAsync(agent.Id, "reasoning", null, Ct);
        Assert.Equal(Microsoft.Extensions.AI.ReasoningEffort.High, loaded!.ReasoningEffort);
        Assert.Equal(Microsoft.Extensions.AI.ReasoningOutput.Summary, loaded.ReasoningOutput);
        Assert.Equal(AgentDelegationMode.FirstLevelAgents, loaded.DelegationMode);
    }

    [Fact]
    public async Task Register_KeepsProviderOptions()
    {
        if (_dataSource is null) return;
        var store = new PostgresAgentRegistry(_dataSource);
        var agent = Agent(AgentId.Create(), "provider-options", "tuned", 1) with
        {
            ProviderOptions = new Dictionary<string, string> { ["PromptCaching"] = "true", ["CacheTtl"] = "1h" }
        };
        await store.RegisterAsync(agent, Ct);

        var loaded = await store.GetAsync(agent.Id, "provider-options", null, Ct);
        Assert.Equal("true", loaded!.ProviderOptions!["PromptCaching"]);
        Assert.Equal("1h", loaded.ProviderOptions["CacheTtl"]);
    }

    [Fact]
    public async Task Get_ResolvesTheNewestVersionOrAnExplicitOneAndHonoursTenantVisibility()
    {
        if (_dataSource is null) return;
        var store = new PostgresAgentRegistry(_dataSource);
        var id = AgentId.Create();
        var v1 = Agent(id, "a", "v1", 1);
        var v2 = Agent(id, "a", "v2", 2);
        await store.RegisterAsync(v1, Ct);
        await store.RegisterAsync(v2, Ct);

        Assert.Equal("v2", (await store.GetAsync(id, "a", null, Ct))!.Name);
        Assert.Equal("v1", (await store.GetAsync(id, "a", v1.VersionId, Ct))!.Name);
        Assert.Null(await store.GetAsync(id, "b", null, Ct));
        Assert.Null(await store.GetAsync(id, "a", AgentVersionId.Create(), Ct));

        var shared = Agent(AgentId.Create(), "", "shared", 3);
        await store.RegisterAsync(shared, Ct);
        Assert.Equal("shared", (await store.GetAsync(shared.Id, "b", null, Ct))!.Name);
        Assert.Equal(["x"], (await store.GetAsync(id, "a", null, Ct))!.Tags);
    }

    [Fact]
    public async Task List_ReturnsOneNewestVersionPerAgentForTheTenantPlusSharedAgents()
    {
        if (_dataSource is null) return;
        var store = new PostgresAgentRegistry(_dataSource);
        var id = AgentId.Create();
        await store.RegisterAsync(Agent(id, "a", "old", 1), Ct);
        await store.RegisterAsync(Agent(id, "a", "new", 2), Ct);
        await store.RegisterAsync(Agent(AgentId.Create(), "b", "foreign", 3), Ct);
        await store.RegisterAsync(Agent(AgentId.Create(), "", "shared", 4), Ct);

        Assert.Equal(["shared", "new"], (await store.ListAsync("a", Ct)).Select(a => a.Name));
        Assert.Equal(["shared", "foreign"], (await store.ListAsync("b", Ct)).Select(a => a.Name));
    }

    [Fact]
    public async Task Register_SameVersionReplacesAndDeleteOnlyRemovesTheTenantsOwnVersions()
    {
        if (_dataSource is null) return;
        var store = new PostgresAgentRegistry(_dataSource);
        var id = AgentId.Create();
        var version = AgentVersionId.Create();
        await store.RegisterAsync(Agent(id, "a", "first", 1, version), Ct);
        await store.RegisterAsync(Agent(id, "a", "second", 1, version), Ct);
        Assert.Equal("second", (await store.GetAsync(id, "a", version, Ct))!.Name);
        Assert.Single(await store.ListAsync("a", Ct));

        Assert.False(await store.DeleteAsync(id, "b", Ct));
        Assert.True(await store.DeleteAsync(id, "a", Ct));
        Assert.Null(await store.GetAsync(id, "a", null, Ct));
        Assert.False(await store.DeleteAsync(id, "a", Ct));
    }
}

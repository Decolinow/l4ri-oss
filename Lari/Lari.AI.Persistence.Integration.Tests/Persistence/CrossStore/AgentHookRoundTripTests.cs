using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Persistence.MongoDB.Agents;
using MongoDB.Driver;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// Agent hooks authored through the admin API are stored with the agent record. The arguments are plain
/// values (<c>string</c>, <c>long</c>, <c>double</c>, <c>bool</c>, <c>null</c>, nested dictionaries and lists) and must
/// serialize back to the same JSON after a store round trip, and a command hook must keep its id only.
/// </summary>
public sealed class AgentHookRoundTripTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal static AgentDefinition AgentWithHooks()
    {
        var arguments = new Dictionary<string, object>
        {
            ["limit"] = 5L,
            ["ratio"] = 1.5d,
            ["on"] = true,
            ["text"] = "hello",
            ["tags"] = new List<object?> { "a", 2L },
            ["nested"] = new Dictionary<string, object?> { ["x"] = true, ["deep"] = new Dictionary<string, object?> { ["y"] = "z" } }
        };
        return new AgentDefinition
        {
            Id = AgentId.Create(),
            VersionId = AgentVersionId.Create(),
            Name = "hooked",
            Description = "d",
            TenantId = "tenant-hooks",
            CreatedAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            Hooks =
            [
                new AgentHookDefinition(
                    "tool", AgentRunEventType.RunCompleted, new HookAction(HookActionType.ExecuteTool, "search", arguments),
                    true, "type == 'RunCompleted'"),
                new AgentHookDefinition(
                    "command", AgentRunEventType.RunFailed, new HookAction(HookActionType.BashCommand, "audit-log"),
                    false)
            ]
        };
    }

    internal static void AssertRoundTrip(AgentDefinition expected, AgentDefinition? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal(2, actual.Hooks.Count);
        var tool = actual.Hooks[0];
        Assert.Equal("tool", tool.Name);
        Assert.Equal(AgentRunEventType.RunCompleted, tool.EventType);
        Assert.Equal(HookActionType.ExecuteTool, tool.Action.Type);
        Assert.Equal("search", tool.Action.Target);
        Assert.Equal("type == 'RunCompleted'", tool.Condition);
        // JSONB does not keep property order, so compare the JSON structurally.
        Assert.True(
            System.Text.Json.Nodes.JsonNode.DeepEquals(
                JsonSerializer.SerializeToNode(expected.Hooks[0].Action.Arguments),
                JsonSerializer.SerializeToNode(tool.Action.Arguments)),
            JsonSerializer.Serialize(tool.Action.Arguments));

        var command = actual.Hooks[1];
        Assert.Equal(HookActionType.BashCommand, command.Action.Type);
        Assert.Equal("audit-log", command.Action.Target);
        Assert.False(command.IsEnabled);
        Assert.True(command.Action.Arguments is null || command.Action.Arguments.Count == 0);
    }

    // The PostgreSQL case lives in PostgresAgentRegistryTests, which owns the agent table for its run.

    [Fact]
    public async Task MongoKeepsTheResponseSchema()
    {
        var database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_agent_schema"));
        if (database is null)
        {
            Assert.Skip($"MongoDB at {IntegrationInfrastructure.MongoEndpointForDiagnostics} is not reachable.");
        }

        try
        {
            var store = new MongoAgentRegistry(database);
            var agent = AgentWithHooks() with
            {
                ResponseSchema = new AgentResponseSchema("classification", """{"type":"object","required":["label"]}""", Strict: false)
            };
            await store.RegisterAsync(agent, Ct);

            var loaded = await store.GetAsync(agent.Id, agent.TenantId, null, Ct);
            Assert.Equal(agent.ResponseSchema, loaded!.ResponseSchema);
        }
        finally
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(database, Ct);
        }
    }

    [Fact]
    public async Task MongoKeepsHookArgumentsAndCommandHooks()
    {
        var database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_agent_hooks"));
        if (database is null)
        {
            Assert.Skip($"MongoDB at {IntegrationInfrastructure.MongoEndpointForDiagnostics} is not reachable.");
        }

        try
        {
            var store = new MongoAgentRegistry(database);
            var agent = AgentWithHooks();
            await store.RegisterAsync(agent, Ct);

            AssertRoundTrip(agent, await store.GetAsync(agent.Id, agent.TenantId, null, Ct));
        }
        finally
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(database, Ct);
        }
    }
}

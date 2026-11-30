using Lari.AI.Core.Integrations.Domain;
using Lari.AI.Core.Integrations.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Persistence.MongoDB.Integrations;
using MongoDB.Driver;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// The activity <see cref="ApiToolRecord.Annotation"/> and the <see cref="ToolExecutionMode"/> of an API tool and of a discovered MCP tool
/// survive a durable catalog: written, reloaded through a new store object, changed, and read as inline/none when never set.
/// </summary>
public sealed class IntegrationToolMetadataPersistenceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ApiToolRecord NewApiTool(string tenant, string name, string? annotation, ToolExecutionMode mode)
        => new(
            Guid.NewGuid(), tenant, name, name, "d", "GET", "https://example.test/x", null, "application/json",
            new Dictionary<string, string>(), [], true, ToolRisk.Write, true, [], [], 10, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)
        {
            Annotation = annotation,
            ExecutionMode = mode
        };

    private static McpServerRecord NewServer(string tenant, string name)
        => new(
            Guid.NewGuid(), tenant, name, "not-launched", "", null, true,
            [
                new ManagedMcpTool("send", "send_x", "d", "{}", [new ToolParameterDescriptor("to", null, "string", true)], true, ToolRisk.Write, true, [], [])
                {
                    Annotation = "Sending to ${to}",
                    ExecutionMode = ToolExecutionMode.Background
                },
                new ManagedMcpTool("read", "read_x", "d", "{}", [], true, ToolRisk.ReadOnly, false, [], [])
            ],
            "Ready", null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    private static async Task AssertRoundTripAsync(Func<IIntegrationCatalogStore> newStore, string tenant)
    {
        var background = NewApiTool(tenant, "bg", "Sending ${to}", ToolExecutionMode.Background);
        var inline = NewApiTool(tenant, "plain", null, ToolExecutionMode.Inline);
        var server = NewServer(tenant, "mcp");
        var writer = newStore();
        await writer.UpsertApiToolAsync(background, Ct);
        await writer.UpsertApiToolAsync(inline, Ct);
        await writer.UpsertMcpServerAsync(server, Ct);

        var reader = newStore();
        var loadedBackground = await reader.GetApiToolAsync(background.Id, tenant, Ct);
        var loadedInline = await reader.GetApiToolAsync(inline.Id, tenant, Ct);
        var loadedServer = await reader.GetMcpServerAsync(server.Id, tenant, Ct);

        Assert.Equal("Sending ${to}", loadedBackground!.Annotation);
        Assert.Equal(ToolExecutionMode.Background, loadedBackground.ExecutionMode);
        Assert.Null(loadedInline!.Annotation);
        Assert.Equal(ToolExecutionMode.Inline, loadedInline.ExecutionMode);
        var send = loadedServer!.Tools.Single(t => t.SourceName == "send");
        var read = loadedServer.Tools.Single(t => t.SourceName == "read");
        Assert.Equal("Sending to ${to}", send.Annotation);
        Assert.Equal(ToolExecutionMode.Background, send.ExecutionMode);
        Assert.Null(read.Annotation);
        Assert.Equal(ToolExecutionMode.Inline, read.ExecutionMode);

        // An edit that clears the annotation and returns the tool to inline is kept, not merged with the old values.
        await writer.UpsertApiToolAsync(background with { Annotation = null, ExecutionMode = ToolExecutionMode.Inline }, Ct);
        var edited = await newStore().GetApiToolAsync(background.Id, tenant, Ct);
        Assert.Null(edited!.Annotation);
        Assert.Equal(ToolExecutionMode.Inline, edited.ExecutionMode);

        var listed = await newStore().ListApiToolsAsync(tenant, Ct);
        Assert.Equal(2, listed.Count);
    }

    [Fact]
    public async Task Mongo_KeepsAnnotationAndExecutionModeOfApiAndMcpTools()
    {
        var database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_tool_metadata"));
        if (database is null)
        {
            Assert.Skip($"MongoDB at {IntegrationInfrastructure.MongoEndpointForDiagnostics} is not reachable.");
        }

        try
        {
            await new MongoIntegrationCatalogStore(database!).MigrateAsync(Ct);
            await AssertRoundTripAsync(() => new MongoIntegrationCatalogStore(database!), $"tenant-{Guid.NewGuid():N}");
        }
        finally
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(database!, Ct);
        }
    }

}

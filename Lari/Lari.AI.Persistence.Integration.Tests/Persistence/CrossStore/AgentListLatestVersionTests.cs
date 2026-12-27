using Lari.AI.Core.Agents.Domain;
using Lari.AI.Persistence.MongoDB.Agents;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Listing agents returns the newest version of each one, whatever the order the versions were saved in.</summary>
public sealed class AgentListLatestVersionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task MongoListsOnlyTheNewestVersionOfEachAgent()
    {
        var database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_agent_latest"));
        if (database is null)
        {
            Assert.Skip($"MongoDB at {IntegrationInfrastructure.MongoEndpointForDiagnostics} is not reachable.");
        }

        try
        {
            var store = new MongoAgentRegistry(database);
            var first = Version(AgentId.Create(), "tenant-a", "old", 1);
            var newer = Version(first.Id, "tenant-a", "new", 2);
            var shared = Version(AgentId.Create(), string.Empty, "shared", 3);
            var other = Version(AgentId.Create(), "tenant-b", "other", 4);
            foreach (var agent in new[] { newer, first, shared, other })
            {
                await store.RegisterAsync(agent, Ct);
            }

            var listed = await store.ListAsync("tenant-a", Ct);

            Assert.Equal(["shared", "new"], listed.Select(agent => agent.Name));
        }
        finally
        {
            await database.Client.DropDatabaseAsync(database.DatabaseNamespace.DatabaseName, Ct);
        }
    }

    private static AgentDefinition Version(AgentId id, string tenantId, string name, int day) => new()
    {
        Id = id,
        VersionId = AgentVersionId.Create(),
        Name = name,
        Description = "d",
        TenantId = tenantId,
        CreatedAt = new DateTimeOffset(2026, 1, day, 0, 0, 0, TimeSpan.Zero)
    };
}

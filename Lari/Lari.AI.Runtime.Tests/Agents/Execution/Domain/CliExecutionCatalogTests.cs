using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Runtime.Agents.Execution.Cli;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

public sealed class CliExecutionCatalogTests
{
    private static readonly CliProviderConnection Connection = new("connection", "openai", "connection-v1", true, ["model"]);
    private static readonly CliExecutionProfile Profile = new("profile", "tenant-a", AgentExecutionKinds.Codex, "profile-v1", true, [Connection]);

    [Fact]
    public void ResolvesOnlyExactTenantKindConnectionAndModel()
    {
        var catalog = new CliExecutionCatalog([Profile]);
        var agent = AgentDefinitions.CreateDefault("agent", "test") with
        {
            ExecutionKind = AgentExecutionKinds.Codex,
            ExecutionProfileId = "profile",
            ProviderConnectionId = "connection",
            ModelId = "model"
        };

        var selection = catalog.Resolve("tenant-a", agent);
        Assert.Equal("profile-v1", selection.Profile.Revision);
        Assert.Equal("connection-v1", selection.Connection.Revision);
        Assert.Throws<LariException>(() => catalog.Resolve("tenant-b", agent));
        Assert.Throws<LariException>(() => catalog.Resolve("tenant-a", agent with { ExecutionKind = AgentExecutionKinds.OpenCode }));
        Assert.Throws<LariException>(() => catalog.Resolve("tenant-a", agent with { ProviderConnectionId = "other" }));
        Assert.Throws<LariException>(() => catalog.Resolve("tenant-a", agent with { ModelId = "other" }));
    }

    [Fact]
    public void RejectsDisabledProfilesAndConnections()
    {
        var agent = AgentDefinitions.CreateDefault("agent", "test") with
        {
            ExecutionKind = AgentExecutionKinds.Codex,
            ExecutionProfileId = "profile",
            ProviderConnectionId = "connection",
            ModelId = "model"
        };
        Assert.Throws<LariException>(() => new CliExecutionCatalog([Profile with { IsEnabled = false }]).Resolve("tenant-a", agent));
        Assert.Throws<LariException>(() => new CliExecutionCatalog([Profile with
        {
            Connections = [Connection with { IsEnabled = false }]
        }]).Resolve("tenant-a", agent));
        Assert.Throws<ArgumentException>(() => new CliExecutionCatalog([Profile, Profile]));
    }
}

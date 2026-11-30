using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Tools.Domain;
using Xunit;
using System.Text.Json;

namespace Lari.AI.Core.Tests.Agents.Domain;

public class AgentDefinitionsTests
{
    [Fact]
    public void LegacyDefinitionDefaultsToLariExecution()
    {
        var agent = AgentDefinitions.CreateDefault("Agent", "desc");
        var json = JsonSerializer.Serialize(agent);
        using var document = JsonDocument.Parse(json);
        var fields = document.RootElement.EnumerateObject()
            .Where(property => property.Name is not ("ExecutionKind" or "ExecutionProfileId" or "ProviderConnectionId"))
            .ToDictionary(property => property.Name, property => property.Value);

        var restored = JsonSerializer.Deserialize<AgentDefinition>(JsonSerializer.Serialize(fields));

        Assert.NotNull(restored);
        Assert.Equal(AgentExecutionKinds.Lari, restored.ExecutionKind);
        Assert.Null(restored.ExecutionProfileId);
        Assert.Null(restored.ProviderConnectionId);
    }

    [Fact]
    public void ExecutionSettingsRoundTrip()
    {
        var agent = AgentDefinitions.CreateDefault("Agent", "desc") with
        {
            ExecutionKind = AgentExecutionKinds.Codex,
            ExecutionProfileId = "profile",
            ProviderConnectionId = "connection"
        };

        var restored = JsonSerializer.Deserialize<AgentDefinition>(JsonSerializer.Serialize(agent));

        Assert.Equal(AgentExecutionKinds.Codex, restored!.ExecutionKind);
        Assert.Equal("profile", restored.ExecutionProfileId);
        Assert.Equal("connection", restored.ProviderConnectionId);
    }
    [Fact]
    public void CreateDefault_ReturnsAgentWithFreshUniqueIdAndVersion()
    {
        var first = AgentDefinitions.CreateDefault("Agent", "desc");
        var second = AgentDefinitions.CreateDefault("Agent", "desc");

        Assert.NotEqual(first.Id, second.Id);
        Assert.NotEqual(first.VersionId, second.VersionId);
    }

    [Fact]
    public void CreateDefault_WhenOptionalCollectionsOmitted_DefaultsToEmptyNotNull()
    {
        var agent = AgentDefinitions.CreateDefault("Agent", "desc");

        Assert.Empty(agent.SkillBindings);
        Assert.Empty(agent.SubAgents);
        Assert.Empty(agent.Tools);
        Assert.Empty(agent.KnowledgeBases);
        Assert.Empty(agent.Hooks);
        Assert.Empty(agent.Tags);
        Assert.Empty(agent.RequiredRoles);
        Assert.Empty(agent.RequiredProfiles);
        Assert.Empty(agent.DelegationTargets);
    }

    [Fact]
    public void CreateDefault_AppliesConservativeSecurityDefaults()
    {
        var agent = AgentDefinitions.CreateDefault("Agent", "desc");

        Assert.Equal(ToolRisk.ReadOnly, agent.Risk);
        Assert.False(agent.RequiresApproval);
        Assert.True(agent.IsEnabled);
    }

    [Fact]
    public void CreateDefault_PropagatesDelegationTargets()
    {
        var targetId = AgentId.Create();

        var agent = AgentDefinitions.CreateDefault("Agent", "desc", delegationTargets: [targetId]);

        Assert.Equal([targetId], agent.DelegationTargets);
    }

    [Fact]
    public void CreateDefault_PropagatesSkillBindings()
    {
        var binding = new AgentSkillBinding("finance.reconcile-bank-statement");

        var agent = AgentDefinitions.CreateDefault("Agent", "desc", skillBindings: [binding]);

        Assert.Equal([binding], agent.SkillBindings);
    }
}

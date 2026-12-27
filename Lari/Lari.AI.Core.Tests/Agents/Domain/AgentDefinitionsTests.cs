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

    [Fact]
    public void SeedContentHash_CoversTheResponseSchemaAndTheOutputCap()
    {
        var seed = SeededAgent();
        var hash = AgentDefinitions.ComputeSeedContentHash(seed);

        AgentDefinition[] changed =
        [
            seed with { ResponseSchema = null },
            seed with { ResponseSchema = seed.ResponseSchema! with { Name = "other" } },
            seed with { ResponseSchema = seed.ResponseSchema! with { SchemaJson = """{"type":"object","required":[]}""" } },
            seed with { ResponseSchema = seed.ResponseSchema! with { Strict = false } },
            seed with { MaxOutputTokens = null },
            seed with { MaxOutputTokens = 4_001 }
        ];

        Assert.All(changed, agent => Assert.NotEqual(hash, AgentDefinitions.ComputeSeedContentHash(agent)));
    }

    [Fact]
    public void MatchesItsSeed_FollowsTheResponseSchemaAndTheOutputCapOfAStampedAgent()
    {
        var seed = SeededAgent();
        var stamped = seed with { SeedContentHash = AgentDefinitions.ComputeSeedContentHash(seed) };
        var bare = seed with { ResponseSchema = null, MaxOutputTokens = null };
        bare = bare with { SeedContentHash = AgentDefinitions.ComputeSeedContentHash(bare) };

        Assert.True(AgentDefinitions.MatchesItsSeed(stamped));
        Assert.False(AgentDefinitions.MatchesItsSeed(stamped with { MaxOutputTokens = 100 }));
        Assert.False(AgentDefinitions.MatchesItsSeed(stamped with { ResponseSchema = null }));
        Assert.True(AgentDefinitions.MatchesItsSeed(bare));
        Assert.False(AgentDefinitions.MatchesItsSeed(bare with { MaxOutputTokens = 100 }));
        Assert.False(AgentDefinitions.MatchesItsSeed(bare with { ResponseSchema = seed.ResponseSchema }));
    }

    [Fact]
    public void MatchesItsSeed_AcceptsAStampOfTheFirstFormulaUntilACoveredFieldChanges()
    {
        // SHA-256 of the first formula for this agent, as stores already hold it.
        const string StoredStamp = "d9e8c1c59562c2e678021b346168bdf5e97b6b1b9af90eb0841c54b105cfa666";
        var stored = SeededAgent() with { SeedContentHash = StoredStamp };

        Assert.True(AgentDefinitions.MatchesItsSeed(stored));
        Assert.False(AgentDefinitions.MatchesItsSeed(stored with { SystemPrompt = "Edited." }));
        Assert.NotEqual(StoredStamp, AgentDefinitions.ComputeSeedContentHash(stored));
    }

    private static AgentDefinition SeededAgent()
        => AgentDefinitions.CreateDefault("Writer", "Writes.", "Write.", ownerModule: "module") with
        {
            ResponseSchema = new AgentResponseSchema("answer", """{"type":"object"}"""),
            MaxOutputTokens = 4_000
        };
}

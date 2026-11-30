using Lari.AI.Core.Agents.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Agents.Domain;

public class AgentDefinitionPolicyBindingTests
{
    [Fact]
    public void CreateDefault_WithoutPolicies_LeavesBindingNull()
    {
        var agent = AgentDefinitions.CreateDefault("Agent", "desc");

        Assert.Null(agent.RagPolicyId);
        Assert.Null(agent.MemoryPolicyId);
    }

    [Fact]
    public void CreateDefault_PropagatesPolicyBindings()
    {
        var ragPolicyId = Guid.NewGuid();
        var memoryPolicyId = Guid.NewGuid();

        var agent = AgentDefinitions.CreateDefault(
            "Agent",
            "desc",
            ragPolicyId: ragPolicyId,
            memoryPolicyId: memoryPolicyId);

        Assert.Equal(ragPolicyId, agent.RagPolicyId);
        Assert.Equal(memoryPolicyId, agent.MemoryPolicyId);
    }

    [Fact]
    public void With_UpdatesBindingsIndependently()
    {
        var agent = AgentDefinitions.CreateDefault("Agent", "desc")
            with
        { RagPolicyId = Guid.NewGuid() };

        Assert.NotNull(agent.RagPolicyId);
        Assert.Null(agent.MemoryPolicyId);
    }
}

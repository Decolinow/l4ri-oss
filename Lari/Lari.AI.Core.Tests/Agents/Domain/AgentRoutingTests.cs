using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Placeholders.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Agents.Domain;

public sealed class AgentRoutingTests
{
    [Fact]
    public void CreateDefault_PreservesLegacyExplicitDelegationDefaults()
    {
        var agent = AgentDefinitions.CreateDefault("custom", "description");

        Assert.Equal(AgentKind.Custom, agent.Kind);
        Assert.Equal(AgentDelegationMode.Explicit, agent.DelegationMode);
        Assert.False(agent.AutoDelegateToAllAgents);
    }

    [Fact]
    public void PlaceholderValidation_ReservesBuiltInDefaultAgentNamespace()
    {
        var definition = new PlaceholderDefinition
        {
            Name = "defaultAgent.routingContext",
            Source = PlaceholderSourceKind.Fixed,
            Value = "tenant override"
        };

        Assert.Throws<ArgumentException>(() => PlaceholderValidation.EnsureValid(definition));
    }
}

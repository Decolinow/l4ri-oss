using Lari.AI.Core.Agents.Domain;
using Lari.AI.Runtime.Placeholders.Application;
using Xunit;

namespace Lari.AI.Runtime.Tests.Placeholders;

public sealed class RoutingContextNoSilentLossTests
{
    private static AgentRoutingSummary Agent(int index, int capabilities = 0)
        => new(AgentId.Create(), $"Agent {index:000}", "Does things", null,
            Enumerable.Range(0, capabilities).Select(i => $"cap{i}").ToArray(), [])
        {
            TotalCapabilities = capabilities + 3
        };

    [Fact]
    public void TheContextSaysHowManyAgentsAreNotListed()
    {
        var snapshot = new AgentTopologySnapshot([Agent(1), Agent(2)], DateTimeOffset.UtcNow, "v") { TotalFirstLevelAgents = 7 };

        var text = new DefaultAgentRoutingContextFormatter().FormatRoutingContext(snapshot);

        Assert.Contains("5 more agents are not listed here (7 in total)", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ACapabilityListSaysHowManyMoreThereAre()
    {
        var snapshot = new AgentTopologySnapshot([Agent(1, capabilities: 2)], DateTimeOffset.UtcNow, "v");

        var text = new DefaultAgentRoutingContextFormatter().FormatFirstLevelAgents(snapshot);

        Assert.Contains("cap0, cap1 (+3 more)", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ADefaultContextHoldsMoreThanThirtyTwoAgents()
    {
        var agents = Enumerable.Range(0, 80).Select(i => Agent(i)).ToArray();
        var snapshot = new AgentTopologySnapshot(agents, DateTimeOffset.UtcNow, "v");

        var text = new DefaultAgentRoutingContextFormatter().FormatRoutingContext(snapshot);

        Assert.Contains("Agent 079", text, StringComparison.Ordinal);
        Assert.DoesNotContain("more agents are not listed", text, StringComparison.Ordinal);
    }

    [Fact]
    public void AContextOverTheSizeLimitIsCutAtALineAndSaysSo()
    {
        var agents = Enumerable.Range(0, 80).Select(i => Agent(i)).ToArray();
        var snapshot = new AgentTopologySnapshot(agents, DateTimeOffset.UtcNow, "v");

        var text = new DefaultAgentRoutingContextFormatter(new AgentRoutingContextOptions { MaxContextCharacters = 800 }).FormatRoutingContext(snapshot);

        Assert.Contains("more routing context lines were left out", text, StringComparison.Ordinal);
        Assert.True(text.Length <= 800);
    }
}

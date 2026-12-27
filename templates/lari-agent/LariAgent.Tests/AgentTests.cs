using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Providers.Recording;
using Xunit;

namespace LariAgent.Tests;

public sealed class AgentTests
{
    [Fact]
    public async Task Sum_UsesTheToolAndAnswers()
    {
        using var client = new ReplayChatClient(Path.Combine(AppContext.BaseDirectory, "recordings", "sum.jsonl"));
        var host = await AgentHost.CreateAsync(client, "recorded");

        var (answer, events) = await host.AskAsync("What is 2 + 3?", TestContext.Current.CancellationToken);

        Assert.Equal("2 + 3 = 5", answer);
        Assert.Contains(nameof(AgentRunEventType.ToolCallCompleted), events);
        Assert.Equal(0, client.RemainingCalls);
    }
}

using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Runs.Application;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Runs.Application;

public sealed class CompactionSaysWhatItDroppedTests
{
    [Fact]
    public async Task TheExtractiveSummaryCountsTheDroppedMessagesAndKeepsMoreThanEight()
    {
        var messages = new List<ChatMessage> { new(ChatRole.System, "system") };
        for (var index = 0; index < 300; index++)
        {
            messages.Add(new ChatMessage(index % 2 == 0 ? ChatRole.User : ChatRole.Assistant, $"message number {index:000} " + new string('z', 150)));
        }

        var budget = new RuntimeContextBudget(
            InputTokenBudget: 1_500, ReservedOutputTokens: 200, MaxHistoryTokens: 1_500, MaxHistoryMessages: 100,
            MaxSummaryTokens: 1_500, MaxToolResponseCharacters: 1_000, CharactersPerToken: 4);
        var compacted = await new ExtractiveContextCompactor().CompactAsync(
            messages, budget.InputTokenBudget, budget, budget.CreateTokenCounter(), CancellationToken.None);

        var summary = Assert.Single(compacted, message => ContextBudgetManager.IsSummary(message));
        var text = ContextBudgetManager.MessageText(summary);
        Assert.Matches(@"\d+ earlier message\(s\) were left out of the context", text);
        Assert.True(text.Split("- ").Length - 1 > 8, "More than eight excerpts are kept when the summary has room for them.");
    }
}

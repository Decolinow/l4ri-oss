using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Runs.Application;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Runs.Application;

public sealed class ExtractiveContextCompactorTests
{
    [Fact]
    public async Task CompactAsync_MatchesContextBudgetManagerCompact()
    {
        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, "You are a helpful assistant."),
            new(ChatRole.User, new string('a', 500)),
            new(ChatRole.Assistant, new string('b', 500)),
            new(ChatRole.User, "The latest request is to identify the decision maker."),
            new(ChatRole.Assistant, "The latest answer is ready.")
        };
        var budget = new RuntimeContextBudget(
            InputTokenBudget: 90,
            ReservedOutputTokens: 20,
            MaxHistoryTokens: 90,
            MaxHistoryMessages: 10,
            MaxSummaryTokens: 20,
            MaxToolResponseCharacters: 1_000,
            CharactersPerToken: 4);
        var compactor = new ExtractiveContextCompactor();
        var tokenCounter = budget.CreateTokenCounter();

        var compacted = await compactor.CompactAsync(
            messages,
            budget.InputTokenBudget,
            budget,
            tokenCounter,
            CancellationToken.None);
        var expected = ContextBudgetManager.Compact(
            messages,
            budget.InputTokenBudget,
            budget.CharactersPerToken,
            budget.MaxSummaryTokens);

        Assert.Equal(
            expected.Select(ContextBudgetManager.MessageText),
            compacted.Select(ContextBudgetManager.MessageText));
    }
}

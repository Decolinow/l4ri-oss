using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Runs.Application;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Runs.Application;

public sealed class HeuristicTokenCounterTests
{
    [Fact]
    public void CountTokens_ForMessages_MatchesContextBudgetManagerEstimate()
    {
        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, "You are a helpful assistant."),
            new(ChatRole.User, "What is the decision maker's role?")
        };
        var counter = new HeuristicTokenCounter(charactersPerToken: 4);

        var counted = counter.CountTokens(messages);
        var estimated = ContextBudgetManager.EstimateTokens(messages, 4);

        Assert.Equal(estimated, counted);
    }

    [Fact]
    public void CountTokens_ForText_UsesTheClampedCharacterRatio()
    {
        var counter = new HeuristicTokenCounter(charactersPerToken: 100, providerName: "openrouter", modelId: "model-alpha");

        var counted = counter.CountTokens(new string('a', 40));

        // charactersPerToken is clamped to 8, so 40 chars -> ceil(40/8) = 5 tokens.
        Assert.Equal(5, counted);
        Assert.Equal("openrouter", counter.ProviderName);
        Assert.Equal("model-alpha", counter.ModelId);
    }

    [Fact]
    public void CreateTokenCounter_OnRuntimeContextBudget_UsesTheBudgetsCharacterRatio()
    {
        var budget = new RuntimeContextBudget(
            InputTokenBudget: 1_000,
            ReservedOutputTokens: 200,
            MaxHistoryTokens: 500,
            MaxHistoryMessages: 10,
            MaxSummaryTokens: 100,
            MaxToolResponseCharacters: 2_000,
            CharactersPerToken: 4);

        var counter = budget.CreateTokenCounter();

        Assert.Equal(ContextBudgetManager.EstimateTextTokens("hello world", 4), counter.CountTokens("hello world"));
    }
}

using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Application;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Runs.Application;

/// <summary>History longer than one summary request is left out, or summarized in passes that carry the summary forward.</summary>
public sealed class SummaryPassesTests
{
    [Fact]
    public async Task ByDefaultOneCallCoversOnlyTheNewestPartAndSaysWhatItLeftOut()
    {
        var model = new RecordingModel();

        await CompactAsync(model, passes: 1);

        var prompt = Assert.Single(model.Prompts);
        Assert.Contains("earlier message(s) omitted", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("number 000", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithMorePassesTheOlderPartIsSummarizedFirstAndCarriedForward()
    {
        var model = new RecordingModel();

        await CompactAsync(model, passes: 8);

        Assert.True(model.Prompts.Count > 1);
        Assert.Contains("number 000", model.Prompts[0], StringComparison.Ordinal);
        for (var index = 1; index < model.Prompts.Count; index++)
        {
            Assert.Contains($"summary {index}", model.Prompts[index], StringComparison.Ordinal);
        }

        Assert.All(model.Prompts, prompt => Assert.DoesNotContain("omitted", prompt, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ThePassesAreBounded()
    {
        var model = new RecordingModel();

        await CompactAsync(model, passes: 2);

        Assert.Equal(2, model.Prompts.Count);
        Assert.Contains("omitted", model.Prompts[0], StringComparison.Ordinal);
    }

    private static async Task CompactAsync(RecordingModel model, int passes)
    {
        var messages = new List<ChatMessage> { new(ChatRole.System, "system") };
        for (var index = 0; index < 100; index++)
        {
            messages.Add(new ChatMessage(index % 2 == 0 ? ChatRole.User : ChatRole.Assistant, $"message number {index:000} " + new string('z', 150)));
        }

        var budget = new RuntimeContextBudget(
            InputTokenBudget: 1_000, ReservedOutputTokens: 200, MaxHistoryTokens: 1_000, MaxHistoryMessages: 100,
            MaxSummaryTokens: 300, MaxToolResponseCharacters: 1_000, CharactersPerToken: 4,
            Strategy: CompactionStrategy.Summarized, SummarizationChatClientName: "summary", MaxSummaryPasses: passes);
        var compactor = new SummarizingContextCompactor(new DefaultChatClientProvider(model), maxSummaryInputCharacters: 4_000);
        await compactor.CompactAsync(
            messages, budget.InputTokenBudget, budget, budget.CreateTokenCounter(), TestContext.Current.CancellationToken);
    }

    private sealed class RecordingModel : IChatClient
    {
        public List<string> Prompts { get; } = [];

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Prompts.Add(string.Concat(messages.Select(message => message.Text)));
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, $"summary {Prompts.Count}")));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}

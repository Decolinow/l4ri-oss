using Lari.AI.Runtime.Runs.Application;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Runs.Application;

public sealed class ConversationHistorySummarizerLimitTests
{
    private sealed class ScriptedClient(params string[] answers) : IChatClient
    {
        public int Calls { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, answers[Math.Min(Calls++, answers.Length - 1)])));

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private static Task<string?> SummarizeAsync(ScriptedClient client)
        => new ConversationHistorySummarizer(null, null).SummarizeAsync(
            client, null, null, [new ChatMessage(ChatRole.User, "hello")],
            maxInputCharactersPerCall: 50_000, summaryTokens: 100, charactersPerToken: 4, maxOutputTokens: 500,
            TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

    private static string Paragraphs(int count) => string.Join("\n\n", Enumerable.Range(0, count).Select(i => $"Paragraph {i} is a complete thought."));

    [Fact]
    public void ResultsOfTheMemoryToolsAreLeftOutOfTheSummaryInput()
    {
        const string secret = "Lives at 12 Elm Street";
        var messages = new List<ChatMessage>
        {
            new(ChatRole.User, "where do I live?"),
            new(ChatRole.Assistant, [new FunctionCallContent("c1", "search_memory"), new FunctionCallContent("c2", "lookup_order")]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", secret), new FunctionResultContent("c2", "order 77 shipped")])
        };

        var cleaned = ConversationHistorySummarizer.WithoutMemoryToolResults(messages);

        var results = cleaned.SelectMany(message => message.Contents).OfType<FunctionResultContent>().ToList();
        Assert.DoesNotContain(results, result => result.Result?.ToString()?.Contains(secret, StringComparison.Ordinal) == true);
        Assert.Contains(results, result => result.CallId == "c2" && result.Result?.ToString() == "order 77 shipped");
        Assert.Contains(secret, messages[2].Contents.OfType<FunctionResultContent>().First().Result?.ToString());
    }

    [Fact]
    public async Task ASummaryOverTheLimit_IsReplacedByTheShorterVersionTheModelWritesOnRequest()
    {
        var client = new ScriptedClient(Paragraphs(40), "Short summary.");

        var summary = await SummarizeAsync(client);

        Assert.Equal("Short summary.", summary);
        Assert.Equal(2, client.Calls);
    }

    [Fact]
    public async Task ASummaryThatStaysOverTheLimit_IsCutAtTheEndOfAParagraph()
    {
        var client = new ScriptedClient(Paragraphs(40), Paragraphs(30));

        var summary = await SummarizeAsync(client);

        Assert.NotNull(summary);
        Assert.True(summary.Length <= 600);
        Assert.EndsWith("complete thought.", summary);
    }

    [Fact]
    public void CutAtBoundary_FallsBackToASentenceThenToAHardCut()
    {
        Assert.Equal("One two three four.", ConversationHistorySummarizer.CutAtBoundary("One two three four. Five six seven eight nine ten", 30));
        Assert.Equal(new string('x', 10), ConversationHistorySummarizer.CutAtBoundary(new string('x', 25), 10));
    }

    [Fact]
    public async Task ASummaryWithinTheLimit_CostsOneCall()
    {
        var client = new ScriptedClient("Fits.");

        Assert.Equal("Fits.", await SummarizeAsync(client));
        Assert.Equal(1, client.Calls);
    }
}

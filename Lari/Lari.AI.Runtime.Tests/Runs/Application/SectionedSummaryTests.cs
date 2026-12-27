using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Runs.Application;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Runtime.Tests.Runs.Application;

/// <summary>Opt-in history summary kept in sections; over its size, the least important section is cut.</summary>
public sealed class SectionedSummaryTests
{
    private static readonly string Goals = "## Goals and preferences\nThe user wants the report in French.";
    private static readonly string Facts = "## Facts and identifiers\nOrder number 7731.";
    private static readonly string Done = "## Work done\n" + new string('d', 300);
    private static readonly string Other = "## Other\n" + new string('o', 300);

    [Fact]
    public async Task ByDefaultNoSectionsAreAskedFor()
    {
        var client = new RecordingClient("A summary.");

        await SummarizeAsync(client, sectioned: false);

        Assert.DoesNotContain("## Goals and preferences", Assert.Single(client.Instructions), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WhenOnTheSectionsAreAskedFor()
    {
        var client = new RecordingClient(Goals);

        var summary = await SummarizeAsync(client, sectioned: true);

        var instructions = Assert.Single(client.Instructions);
        Assert.Contains("## Goals and preferences", instructions, StringComparison.Ordinal);
        Assert.Contains("## Other", instructions, StringComparison.Ordinal);
        Assert.Equal(Goals, summary);
    }

    [Fact]
    public async Task OverTheSizeTheLeastImportantSectionIsCutWithoutAnotherCall()
    {
        // The limit is 600 characters. Written out of order: the rank decides, not the position.
        var client = new RecordingClient(string.Join("\n\n", Goals, Other, Facts, Done));

        var summary = await SummarizeAsync(client, sectioned: true);

        Assert.Single(client.Instructions);
        Assert.Equal(string.Join("\n\n", Goals, Facts, Done), summary);
    }

    [Fact]
    public async Task TextOutsideTheSectionsAndUnknownSectionsGoFirst()
    {
        var client = new RecordingClient(string.Join("\n\n", new string('p', 300), Goals, "## Musings\n" + new string('m', 300), Done));

        var summary = await SummarizeAsync(client, sectioned: true);

        Assert.Equal(string.Join("\n\n", Goals, Done), summary);
    }

    [Fact]
    public async Task AnAnswerWithoutSectionsIsShortenedAsBefore()
    {
        var client = new RecordingClient(new string('x', 900), "Short.");

        var summary = await SummarizeAsync(client, sectioned: true);

        Assert.Equal("Short.", summary);
        Assert.Equal(2, client.Instructions.Count);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("true", true)]
    public void TheSettingIsOffUnlessConfigured(string? value, bool expected)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLariAgentExecutionRuntime(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Runtime:Context:SectionedSummaries"] = value,
                ["Runtime:Context:UnifiedSummaries"] = value
            }).Build());
        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<RuntimeContextOptions>();

        Assert.Equal(expected, options.SectionedSummaries);
        Assert.Equal(expected, options.UnifiedSummaries);
    }

    private static Task<string?> SummarizeAsync(RecordingClient client, bool sectioned)
        => new ConversationHistorySummarizer(null, null, sectioned: sectioned).SummarizeAsync(
            client, null, null, [new ChatMessage(ChatRole.User, "hello")],
            maxInputCharactersPerCall: 50_000, summaryTokens: 100, charactersPerToken: 4, maxOutputTokens: 500,
            TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

    private sealed class RecordingClient(params string[] answers) : IChatClient
    {
        public List<string> Instructions { get; } = [];

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Instructions.Add(messages.First().Text);
            return Task.FromResult(new ChatResponse(
                new ChatMessage(ChatRole.Assistant, answers[Math.Min(Instructions.Count - 1, answers.Length - 1)])));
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

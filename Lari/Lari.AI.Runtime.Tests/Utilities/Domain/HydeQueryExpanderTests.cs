using Lari.AI.Runtime.Retrieval.Application;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Utilities.Domain;

public sealed class HydeQueryExpanderTests
{
    [Fact]
    public async Task ExpandAsync_WithValidQuery_ReturnsOriginalPlusHypotheticalAnswers()
    {
        // Arrange
        var chatClient = new FakeChatClient(
            "Answer 1: This is a hypothetical answer about pricing.\n" +
            "Answer 2: Another possible response about cost.\n" +
            "Answer 3: Yet another answer about subscription fees.");
        var expander = new HydeQueryExpander(chatClient);

        // Act
        var results = await expander.ExpandAsync("What is the pricing?", count: 3, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(4, results.Count); // Original + 3 hypothetical
        Assert.Equal("What is the pricing?", results[0]); // Original query first
        Assert.Contains("pricing", results[1], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("cost", results[2], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("subscription", results[3], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExpandAsync_WithEmptyQuery_ReturnsEmptyList()
    {
        // Arrange
        var chatClient = new FakeChatClient("Should not be called");
        var expander = new HydeQueryExpander(chatClient);

        // Act
        var results = await expander.ExpandAsync(string.Empty, count: 3, TestContext.Current.CancellationToken);

        // Assert
        Assert.Empty(results);
    }

    [Fact]
    public async Task ExpandAsync_WithWhitespaceQuery_ReturnsEmptyList()
    {
        // Arrange
        var chatClient = new FakeChatClient("Should not be called");
        var expander = new HydeQueryExpander(chatClient);

        // Act
        var results = await expander.ExpandAsync("   ", count: 3, TestContext.Current.CancellationToken);

        // Assert
        Assert.Empty(results);
    }

    [Fact]
    public async Task ExpandAsync_WithFewerAnswersThanRequested_ReturnsAvailableAnswers()
    {
        // Arrange
        var chatClient = new FakeChatClient(
            "Answer 1: Only one answer here.");
        var expander = new HydeQueryExpander(chatClient);

        // Act
        var results = await expander.ExpandAsync("Query", count: 3, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(2, results.Count); // Original + 1 hypothetical
        Assert.Equal("Query", results[0]);
    }

    [Fact]
    public async Task ExpandAsync_WithUnformattedResponse_ExtractsContentLines()
    {
        // Arrange
        var chatClient = new FakeChatClient(
            "This is a hypothetical answer about pricing.\n" +
            "Another possible response about cost.\n" +
            "Yet another answer about subscription fees.");
        var expander = new HydeQueryExpander(chatClient);

        // Act
        var results = await expander.ExpandAsync("Query", count: 3, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(4, results.Count); // Original + 3 hypothetical
        Assert.Equal("Query", results[0]);
    }

    [Fact]
    public async Task ExpandAsync_DoesNotSearchTheLeadInSentenceOfTheModel()
    {
        var chatClient = new FakeChatClient(
            "Here are three hypothetical answers to the question:\n" +
            "Answer 1: Plans start at ten dollars a month.\n" +
            "Answer 2: The price depends on the number of seats.\n" +
            "Answer 3: Annual billing is discounted.");
        var expander = new HydeQueryExpander(chatClient);

        var results = await expander.ExpandAsync("What is the pricing?", count: 3, TestContext.Current.CancellationToken);

        Assert.Equal(4, results.Count);
        Assert.DoesNotContain(results, line => line.StartsWith("Here are", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("Plans start at ten dollars a month.", results[1]);
    }

    [Fact]
    public async Task ExpandAsync_JoinsTheLinesThatContinueALabelledAnswer()
    {
        var chatClient = new FakeChatClient(
            "Answer 1: The refund window is thirty days\nfrom the date of purchase.\n" +
            "Answer 2: Refunds are issued to the original payment method.");
        var expander = new HydeQueryExpander(chatClient);

        var results = await expander.ExpandAsync("Refund policy?", count: 3, TestContext.Current.CancellationToken);

        Assert.Equal(3, results.Count);
        Assert.Equal("The refund window is thirty days from the date of purchase.", results[1]);
    }

    [Fact]
    public async Task ExpandAsync_UnlabelledReplyStillDropsALeadInEndingWithAColon()
    {
        var chatClient = new FakeChatClient(
            "Sure, here are some plausible passages:\n" +
            "The warranty covers manufacturing defects for two years.");
        var expander = new HydeQueryExpander(chatClient);

        var results = await expander.ExpandAsync("Warranty?", count: 3, TestContext.Current.CancellationToken);

        Assert.Equal(2, results.Count);
        Assert.StartsWith("The warranty", results[1]);
    }

    private sealed class FakeChatClient : IChatClient
    {
        private readonly string _response;

        public FakeChatClient(string response)
        {
            _response = response;
        }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, _response)));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            throw new NotImplementedException();
        }

        public object? GetService(Type serviceType, object? key = null)
        {
            return null;
        }

        public void Dispose()
        {
        }
    }
}

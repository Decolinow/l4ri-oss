using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Runtime.Retrieval.Application;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Application;

public sealed class ChatModelDescriptionSuggestionServiceTests
{
    [Fact]
    public async Task GenerateAsync_ValidJsonResponse_ReturnsParsedResult()
    {
        var client = new FakeChatClient("""{"description":"A policy about refunds.","confidence":0.87,"evidence":["thirty days","original receipt"]}""");
        var service = new ChatModelDescriptionSuggestionService(new FakeChatClientProvider(client));

        var result = await service.GenerateAsync(
            "tenant-a", "Refund policy content.", "Refund Policy", ["refund"], 500, "auto", 6000,
            TestContext.Current.CancellationToken);

        Assert.Equal("A policy about refunds.", result.Description);
        Assert.Equal(0.87, result.Confidence);
        Assert.Equal(["thirty days", "original receipt"], result.Evidence);
    }

    private sealed class BlockedGate : Lari.AI.Core.Billing.Ports.IModelCallUsageRecorder
    {
        public ValueTask<IAsyncDisposable> BeginCallAsync(
            Lari.AI.Core.Billing.Domain.EmbeddingUsagePurpose purpose, long estimatedTokens, CancellationToken cancellationToken = default)
            => throw new Lari.AI.Core.Billing.Domain.SupportingCallBlockedException(purpose, "budget used up");

        public ValueTask RecordAsync(
            Lari.AI.Core.Billing.Domain.EmbeddingUsagePurpose purpose, string? provider, string? model, UsageDetails? usage,
            CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task GenerateAsync_UsedUpBudget_FailsAsABudgetErrorWithoutCallingTheModel()
    {
        var client = new FakeChatClient("{}");
        var service = new ChatModelDescriptionSuggestionService(new FakeChatClientProvider(client), budgetGate: new BlockedGate());

        var error = await Assert.ThrowsAsync<Lari.AI.Core.Shared.Errors.LariException>(() => service.GenerateAsync(
            "tenant-a", "content", "title", [], 500, null, 6000, TestContext.Current.CancellationToken).AsTask());

        Assert.Equal(Lari.AI.Core.Shared.Errors.LariErrorCategory.BudgetExceeded, error.Category);
        Assert.Equal(0, client.Calls);
    }

    [Fact]
    public async Task GenerateAsync_ResponseWrappedInMarkdownFence_StillParses()
    {
        var client = new FakeChatClient("```json\n{\"description\":\"Fenced.\",\"confidence\":0.5,\"evidence\":[]}\n```");
        var service = new ChatModelDescriptionSuggestionService(new FakeChatClientProvider(client));

        var result = await service.GenerateAsync(
            "tenant-a", "content", "title", [], 500, null, 6000, TestContext.Current.CancellationToken);

        Assert.Equal("Fenced.", result.Description);
    }

    [Fact]
    public async Task GenerateAsync_InvalidJson_ThrowsLlmDescriptionInvalid()
    {
        var client = new FakeChatClient("not json at all");
        var service = new ChatModelDescriptionSuggestionService(new FakeChatClientProvider(client));

        await Assert.ThrowsAsync<LlmDescriptionInvalidException>(() => service.GenerateAsync(
            "tenant-a", "content", "title", [], 500, null, 6000, TestContext.Current.CancellationToken).AsTask());
    }

    [Fact]
    public async Task GenerateAsync_EmptyResponse_ThrowsLlmDescriptionInvalid()
    {
        var client = new FakeChatClient("");
        var service = new ChatModelDescriptionSuggestionService(new FakeChatClientProvider(client));

        await Assert.ThrowsAsync<LlmDescriptionInvalidException>(() => service.GenerateAsync(
            "tenant-a", "content", "title", [], 500, null, 6000, TestContext.Current.CancellationToken).AsTask());
    }

    [Fact]
    public async Task IsAvailableAsync_ReflectsWhetherAChatClientResolves()
    {
        var with = new ChatModelDescriptionSuggestionService(new FakeChatClientProvider(new FakeChatClient("{}")));
        var without = new ChatModelDescriptionSuggestionService(new FakeChatClientProvider(null));

        Assert.True(await with.IsAvailableAsync("tenant-a", TestContext.Current.CancellationToken));
        Assert.False(await without.IsAvailableAsync("tenant-a", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task GenerateAsync_NoChatClientConfigured_ThrowsLlmDescriptionUnavailable()
    {
        var service = new ChatModelDescriptionSuggestionService(new FakeChatClientProvider(null));

        await Assert.ThrowsAsync<LlmDescriptionUnavailableException>(() => service.GenerateAsync(
            "tenant-a", "content", "title", [], 500, null, 6000, TestContext.Current.CancellationToken).AsTask());
    }

    [Fact]
    public async Task GenerateAsync_ClientHangs_ThrowsTimeoutException()
    {
        var client = new HangingChatClient();
        var service = new ChatModelDescriptionSuggestionService(
            new FakeChatClientProvider(client), timeout: TimeSpan.FromMilliseconds(20));

        await Assert.ThrowsAsync<TimeoutException>(() => service.GenerateAsync(
            "tenant-a", "content", "title", [], 500, null, 6000, TestContext.Current.CancellationToken).AsTask());
    }

    [Fact]
    public async Task GenerateAsync_ConfidenceOutOfRange_IsClamped()
    {
        var client = new FakeChatClient("""{"description":"desc","confidence":1.5,"evidence":[]}""");
        var service = new ChatModelDescriptionSuggestionService(new FakeChatClientProvider(client));

        var result = await service.GenerateAsync(
            "tenant-a", "content", "title", [], 500, null, 6000, TestContext.Current.CancellationToken);

        Assert.Equal(1.0, result.Confidence);
    }

    [Fact]
    public async Task GenerateAsync_MoreThanThreeEvidenceItems_IsCappedAtThree()
    {
        var client = new FakeChatClient(
            """{"description":"desc","confidence":0.5,"evidence":["a","b","c","d","e"]}""");
        var service = new ChatModelDescriptionSuggestionService(new FakeChatClientProvider(client));

        var result = await service.GenerateAsync(
            "tenant-a", "content", "title", [], 500, null, 6000, TestContext.Current.CancellationToken);

        Assert.Equal(3, result.Evidence.Count);
    }

    [Fact]
    public async Task GenerateAsync_DescriptionLongerThanMaxCharacters_IsTruncated()
    {
        var longDescription = new string('x', 600);
        var client = new FakeChatClient(
            $$"""{"description":"{{longDescription}}","confidence":0.5,"evidence":[]}""");
        var service = new ChatModelDescriptionSuggestionService(new FakeChatClientProvider(client));

        var result = await service.GenerateAsync(
            "tenant-a", "content", "title", [], maxCharacters: 100, null, 6000, TestContext.Current.CancellationToken);

        Assert.True(result.Description.Length <= 100);
    }

    private sealed class FakeChatClient(string response) : IChatClient
    {
        public int Calls { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(CountedResponse());

        private ChatResponse CountedResponse()
        {
            Calls++;
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, response));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public object? GetService(Type serviceType, object? key = null) => null;

        public void Dispose() { }
    }

    private sealed class HangingChatClient : IChatClient
    {
        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("unreachable");
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public object? GetService(Type serviceType, object? key = null) => null;

        public void Dispose() { }
    }

    private sealed class FakeChatClientProvider(IChatClient? client) : IChatClientProvider
    {
        public IChatClient? GetClient(string? name = null) => client;

        public IReadOnlyList<string> GetRegisteredClientNames() => client is null ? [] : ["fake"];

        public ValueTask<IChatClient?> GetClientAsync(
            string? name, string? tenantId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(client);
    }
}

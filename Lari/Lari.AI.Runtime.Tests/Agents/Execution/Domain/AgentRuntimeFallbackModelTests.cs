using System.Net;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Runs.Application;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Reflection;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>A reserve model answers only when the main provider is unavailable or at its limit, and its usage is billed to it.</summary>
public sealed class AgentRuntimeFallbackModelTests
{
    private static readonly AgentFallbackModel Reserve = new("reserve-model", "backup");

    [Fact]
    public async Task UnavailableProvider_SwitchesToTheReserveModelAndBillsIt()
    {
        var primary = new FakeClient("main", "main-model", new LariException(LariErrorCategory.ModelUnavailable, "down"));
        var backup = new FakeClient("backup", "reserve-model");
        var (events, session) = await RunAsync(primary, backup, [Reserve]);

        Assert.Equal(1, primary.Calls);
        Assert.Equal(1, backup.Calls);
        Assert.Equal("reserve-model", backup.LastOptions!.ModelId);
        Assert.Contains(events, e => e.Type == AgentRunEventType.OutputDeltaProduced && (string?)e.Data == "reserve answer");
        Assert.Contains(events, e => e.Type == AgentRunEventType.RunCompleted);
        var usage = Assert.Single(session.ModelUsage).Value;
        Assert.Equal("backup", usage.Provider);
        Assert.Equal("reserve-model", usage.ModelId);
        Assert.Equal(15, usage.Tokens.TotalTokens);
    }

    [Fact]
    public async Task ByDefault_TheMainModelIsTriedOnceMoreBeforeTheReserve()
    {
        var primary = new FakeClient("main", "main-model", new LariException(LariErrorCategory.ModelUnavailable, "down"));
        var backup = new FakeClient("backup", "reserve-model");
        await RunAsync(primary, backup, [Reserve], retries: new RuntimeLimits().ModelCallRetries);

        Assert.Equal(2, primary.Calls);
        Assert.Equal(1, backup.Calls);
    }

    [Fact]
    public async Task RateLimitedProvider_SwitchesToTheReserveModel()
    {
        var primary = new FakeClient("main", "main-model", new LariException(LariErrorCategory.RateLimited, "429"));
        var backup = new FakeClient("backup", "reserve-model");
        await RunAsync(primary, backup, [Reserve]);

        Assert.Equal(1, backup.Calls);
    }

    [Fact]
    public async Task ServerErrorStatus_SwitchesToTheReserveModel()
    {
        var primary = new FakeClient("main", "main-model", new HttpRequestException("bad gateway", null, HttpStatusCode.BadGateway));
        var backup = new FakeClient("backup", "reserve-model");
        await RunAsync(primary, backup, [Reserve]);

        Assert.Equal(1, backup.Calls);
    }

    [Theory]
    [InlineData(LariErrorCategory.InvalidRequest)]
    [InlineData(LariErrorCategory.PolicyDenied)]
    [InlineData(LariErrorCategory.ContentFiltered)]
    [InlineData(LariErrorCategory.Unauthorized)]
    [InlineData(LariErrorCategory.BudgetExceeded)]
    [InlineData(LariErrorCategory.ProviderError)]
    public async Task ContentOrValidationFailure_NeverSwitchesModel(LariErrorCategory category)
    {
        var primary = new FakeClient("main", "main-model", new LariException(category, "refused"));
        var backup = new FakeClient("backup", "reserve-model");
        var (events, _) = await RunAsync(primary, backup, [Reserve]);

        Assert.Equal(0, backup.Calls);
        Assert.Contains(events, e => e.Type == AgentRunEventType.RunFailed);
    }

    [Fact]
    public async Task WithoutReserveModels_TheFailureStaysTheMainModelsFailure()
    {
        var primary = new FakeClient("main", "main-model", new LariException(LariErrorCategory.ModelUnavailable, "down"));
        var backup = new FakeClient("backup", "reserve-model");
        var (events, _) = await RunAsync(primary, backup, []);

        Assert.Equal(0, backup.Calls);
        Assert.Contains(events, e => e.Type == AgentRunEventType.RunFailed);
    }

    [Fact]
    public async Task SignedReasoningIsNotSentToTheReserveModel()
    {
        // Round one: the main model reasons (signed) and asks for a tool. Round two: it is unavailable, the reserve answers.
        var primary = new FakeClient(
            "main", "main-model", new LariException(LariErrorCategory.ModelUnavailable, "down"),
            firstRound:
            [
                new TextReasoningContent("earlier thought") { ProtectedData = "signature" },
                new FunctionCallContent("call-1", "add", new Dictionary<string, object?> { ["left"] = 2, ["right"] = 3 })
            ]);
        var backup = new FakeClient("backup", "reserve-model");
        await RunAsync(primary, backup, [Reserve], withTool: true);

        var reasoning = backup.LastMessages!.SelectMany(m => m.Contents).OfType<TextReasoningContent>().ToList();
        Assert.True(reasoning.Count > 0, "the readable reasoning stays in the prompt");
        Assert.All(reasoning, content => Assert.Null(content.ProtectedData));
    }

    [Fact]
    public async Task SecondReserveAnswersWhenTheFirstIsAlsoUnavailable()
    {
        var primary = new FakeClient("main", "main-model", new LariException(LariErrorCategory.ModelUnavailable, "down"));
        var backup = new FakeClient("backup", "reserve-model", new LariException(LariErrorCategory.RateLimited, "429"));
        var third = new FakeClient("third", "third-model");
        var (_, session) = await RunAsync(primary, backup, [Reserve, new AgentFallbackModel("third-model", "third")], third);

        Assert.Equal(1, backup.Calls);
        Assert.Equal(1, third.Calls);
        Assert.Equal("third-model", Assert.Single(session.ModelUsage).Value.ModelId);
    }

    [Theory]
    [InlineData(LariErrorCategory.ModelUnavailable, true)]
    [InlineData(LariErrorCategory.RateLimited, true)]
    [InlineData(LariErrorCategory.ProviderQuotaExceeded, true)]
    [InlineData(LariErrorCategory.ContextLimitExceeded, false)]
    [InlineData(LariErrorCategory.InvalidRequest, false)]
    public void Policy_ClassifiesByCategory(LariErrorCategory category, bool expected)
    {
        Assert.Equal(expected, ProviderFallbackPolicy.IsProviderUnavailable(new LariException(category, "x")));
    }

    [Fact]
    public void Policy_TreatsClientErrorStatusAsNotUnavailable()
    {
        Assert.False(ProviderFallbackPolicy.IsProviderUnavailable(new HttpRequestException("bad", null, HttpStatusCode.BadRequest)));
        Assert.True(ProviderFallbackPolicy.IsProviderUnavailable(new HttpRequestException("down")));
        Assert.True(ProviderFallbackPolicy.IsProviderUnavailable(new HttpRequestException("busy", null, HttpStatusCode.TooManyRequests)));
    }

    private static async Task<(List<AgentRunEvent> Events, ChatSession Session)> RunAsync(
        FakeClient primary, FakeClient backup, IReadOnlyList<AgentFallbackModel> reserves, FakeClient? third = null, bool withTool = false, int retries = 0, bool onRefusal = false)
    {
        var token = TestContext.Current.CancellationToken;
        var sessionStore = new InMemoryChatStore();
        var messageStore = sessionStore;
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("TestAgent", "Desc", "System Prompt") with
        {
            ChatClientName = "main",
            ModelId = "main-model",
            FallbackModels = reserves
        };
        var toolRegistry = new InMemoryToolRegistry();
        if (withTool)
        {
            await toolRegistry.RegisterAsync(new ToolHost(), cancellationToken: token);
            var tools = await toolRegistry.ListAsync(ToolQuery.All, cancellationToken: token);
            agent = agent with { Tools = [tools.Single(t => t.Name == "add")] };
        }

        registry.Register(agent);
        var sessionId = Guid.NewGuid();
        await sessionStore.UpsertAsync(new ChatSession(sessionId, "tenant-1", DateTimeOffset.UtcNow), cancellationToken: token);
        var clients = new Dictionary<string, IChatClient>(StringComparer.OrdinalIgnoreCase)
        {
            ["main"] = primary,
            ["backup"] = backup,
        };
        if (third is not null)
        {
            clients["third"] = third;
        }

        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new NamedProvider(clients),
            sessionStore: sessionStore,
            messageStore: messageStore,
            toolRegistry: toolRegistry,
            toolInvoker: new ReflectionToolInvoker(toolRegistry),
            runtimeLimits: new RuntimeLimits { ModelCallRetries = retries, ModelCallRetryDelay = TimeSpan.Zero, FallbackOnRefusal = onRefusal });
        var events = await runtime.RunAsync(
                new AgentRunRequest(agent.Id, "Hello") { SessionId = sessionId.ToString(), TenantId = "tenant-1" },
                cancellationToken: token)
            .ToListAsync(cancellationToken: token);
        var session = await sessionStore.GetAsync(sessionId, "tenant-1", token);
        return (events, session!);
    }

    private sealed class ToolHost
    {
        [System.ComponentModel.Description("Adds two integers.")]
        [ToolName("add")]
        public int Add(int left, int right) => left + right;
    }

    private sealed class NamedProvider(Dictionary<string, IChatClient> clients) : IChatClientProvider
    {
        public IChatClient? GetClient(string? name = null) => clients.GetValueOrDefault(name ?? "main");

        public IReadOnlyList<string> GetRegisteredClientNames() => clients.Keys.ToList();
    }

    [Fact]
    public async Task ARefusalBeforeAnyText_SwitchesToTheReserveModel()
    {
        var primary = new FakeClient("main", "main-model", firstRound: [], firstFinish: ChatFinishReason.ContentFilter);
        var backup = new FakeClient("backup", "reserve-model");
        var (events, session) = await RunAsync(primary, backup, [Reserve], onRefusal: true);

        Assert.Equal(1, backup.Calls);
        Assert.Contains(events, e => e.Type == AgentRunEventType.OutputDeltaProduced && (string?)e.Data == "reserve answer");
        Assert.Equal("reserve-model", Assert.Single(session.ModelUsage).Value.ModelId);
    }

    [Fact]
    public async Task ByDefault_ARefusalStaysRefused()
    {
        var primary = new FakeClient("main", "main-model", firstRound: [], firstFinish: ChatFinishReason.ContentFilter);
        var backup = new FakeClient("backup", "reserve-model");
        await RunAsync(primary, backup, [Reserve]);

        Assert.Equal(0, backup.Calls);
    }

    private sealed class FakeClient(
        string provider, string model, Exception? failure = null, IReadOnlyList<AIContent>? firstRound = null,
        ChatFinishReason? firstFinish = null) : IChatClient
    {
        public int Calls { get; private set; }

        public ChatOptions? LastOptions { get; private set; }

        public List<ChatMessage>? LastMessages { get; private set; }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Calls++;
            LastOptions = options;
            LastMessages = messages.ToList();
            await Task.Yield();
            if (firstRound is not null && Calls == 1)
            {
                yield return new ChatResponseUpdate { Contents = firstRound.ToList(), FinishReason = firstFinish ?? ChatFinishReason.ToolCalls };
                yield break;
            }

            if (failure is not null)
            {
                throw failure;
            }

            yield return new ChatResponseUpdate { Contents = { new TextContent("reserve answer") } };
            yield return new ChatResponseUpdate
            {
                Contents = { new UsageContent(new UsageDetails { InputTokenCount = 10, OutputTokenCount = 5 }) }
            };
        }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata(provider, new Uri("https://example.invalid"), model) : null;

        public void Dispose()
        {
        }
    }
}

using System.Runtime.CompilerServices;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Application;

/// <summary>Run events say why the model stopped and why a run failed.</summary>
public sealed class RunEventOutcomeTests
{
    [Fact]
    public async Task ACutAnswer_CarriesTheFinishReasonOnTheUsageAndTheCompletionEvents()
    {
        var events = await RunAsync(new OneAnswerModel("half an ans", ChatFinishReason.Length));

        Assert.Equal("length", Assert.Single(events, e => e.Type == AgentRunEventType.UsageRecorded).FinishReason);
        Assert.Equal(AgentRunEventType.RunCompleted, events[^1].Type);
        Assert.Equal("length", events[^1].FinishReason);
        Assert.Null(events[^1].Error);
        Assert.True(OutputTruncated(events[^1]));
        Assert.All(
            events.Where(e => e.Type is not (AgentRunEventType.UsageRecorded or AgentRunEventType.RunCompleted)),
            e => Assert.Null(e.FinishReason));
    }

    [Fact]
    public async Task ACompleteAnswer_IsNotMarkedAsTruncated()
    {
        var events = await RunAsync(new OneAnswerModel("the whole answer", ChatFinishReason.Stop));

        Assert.False(OutputTruncated(events[^1]));
    }

    private static bool OutputTruncated(AgentRunEvent completed)
        => System.Text.Json.JsonSerializer.SerializeToElement(completed.Data).GetProperty("outputTruncated").GetBoolean();

    [Fact]
    public async Task ACutStructuredAnswer_FailsWithItsFinishReasonAndReasonCode()
    {
        var events = await RunAsync(
            new OneAnswerModel("""{"label":""", ChatFinishReason.Length),
            new AgentResponseSchema("answer", """{"type":"object"}"""));

        var failed = events[^1];
        Assert.Equal(AgentRunEventType.RunFailed, failed.Type);
        Assert.Equal("length", failed.FinishReason);
        Assert.Equal(new AgentRunError(StructuredOutputErrors.InvalidCode, Retryable: false), failed.Error);
    }

    [Fact]
    public async Task AnEmptyAnswer_FailsAsRetryable()
    {
        var events = await RunAsync(new OneAnswerModel(string.Empty, ChatFinishReason.ContentFilter));

        Assert.Equal("content_filter", events[^1].FinishReason);
        Assert.Equal(new AgentRunError("empty_model_response", Retryable: true), events[^1].Error);
    }

    [Fact]
    public async Task AnAnswerSpentBeforeAnyText_SaysTheOutputLimitWasReachedAndIsNotRetryable()
    {
        var events = await RunAsync(new OneAnswerModel(string.Empty, ChatFinishReason.Length));

        var failed = events[^1];
        Assert.Equal(AgentRunEventType.RunFailed, failed.Type);
        Assert.Equal("length", failed.FinishReason);
        Assert.Contains("output token limit", failed.Message);
        Assert.DoesNotContain("provider configuration", failed.Message);
        Assert.Equal(new AgentRunError("output_limit_reached", Retryable: false), failed.Error);
    }

    [Fact]
    public async Task APassedThroughContextWindowStopReason_CountsAsCutOff()
    {
        var events = await RunAsync(new OneAnswerModel(string.Empty, new ChatFinishReason("model_context_window_exceeded")));

        Assert.Equal(new AgentRunError("output_limit_reached", Retryable: false), events[^1].Error);
    }

    [Theory]
    [InlineData(LariErrorCategory.RateLimited, true)]
    [InlineData(LariErrorCategory.ModelUnavailable, true)]
    [InlineData(LariErrorCategory.ProviderQuotaExceeded, false)]
    [InlineData(LariErrorCategory.ContentFiltered, false)]
    public async Task AProviderFailure_CarriesItsCategoryAndWhetherToRetry(LariErrorCategory category, bool retryable)
    {
        var events = await RunAsync(new OneAnswerModel(string.Empty, null) { Failure = new LariException(category, "refused") });

        var failed = events[^1];
        Assert.Equal(AgentRunEventType.RunFailed, failed.Type);
        Assert.Equal("refused", failed.Message);
        Assert.Equal(new AgentRunError(category.ToString(), retryable), failed.Error);
        Assert.Null(failed.FinishReason);
    }

    [Fact]
    public async Task AnUnclassifiedFailure_IsAnInternalError()
    {
        var events = await RunAsync(new OneAnswerModel(string.Empty, null) { Failure = new InvalidOperationException("boom") });

        Assert.Equal(new AgentRunError(nameof(LariErrorCategory.InternalError), Retryable: false), events[^1].Error);
    }

    private static async Task<List<AgentRunEvent>> RunAsync(IChatClient model, AgentResponseSchema? schema = null)
    {
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("Writer", "Desc", "Write.") with { ResponseSchema = schema };
        registry.Register(agent);
        var runtime = new InMemoryAgentRuntime(agentRegistry: registry, chatClientProvider: new DefaultChatClientProvider(model));

        return await runtime.RunAsync(
                new AgentRunRequest(agent.Id, "Write it.") { TenantId = "tenant-1", UserId = "user-1" },
                cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(cancellationToken: TestContext.Current.CancellationToken);
    }

    private sealed class OneAnswerModel(string answer, ChatFinishReason? finishReason) : IChatClient
    {
        public Exception? Failure { get; init; }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            if (Failure is not null)
            {
                throw Failure;
            }

            if (answer.Length > 0)
            {
                yield return new ChatResponseUpdate { Contents = { new TextContent(answer) } };
            }

            yield return new ChatResponseUpdate
            {
                FinishReason = finishReason,
                Contents = { new UsageContent(new UsageDetails { InputTokenCount = 3, OutputTokenCount = 2 }) }
            };
        }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}

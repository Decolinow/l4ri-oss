using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>
/// A failed model call is logged once (a Warning without a stack for a provider failure, an Error with the exception only for an
/// unexpected one), and a provider stream that goes silent ends the run Failed instead of waiting for the run duration limit.
/// </summary>
public sealed class ModelCallFailureLoggingAndIdleTimeoutTests
{
    private static async Task<(List<AgentRunEvent> Events, RecordingLogger Logger)> RunAsync(
        Func<IAsyncEnumerable<ChatResponseUpdate>> stream,
        RuntimeLimits limits)
    {
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("StreamAgent", "Desc", "System Prompt");
        registry.Register(agent);

        var client = new Mock<IChatClient>();
        client
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<ChatMessage> _, ChatOptions? _, CancellationToken token) => Wrap(stream(), token));

        var logger = new RecordingLogger();
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(client.Object),
            runtimeLimits: limits,
            logger: logger);

        var events = await runtime
            .RunAsync(new AgentRunRequest(agent.Id, "Hello") { TenantId = string.Empty }, cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(cancellationToken: TestContext.Current.CancellationToken);
        return (events, logger);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Wrap(
        IAsyncEnumerable<ChatResponseUpdate> inner,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        await foreach (var update in inner.WithCancellation(token))
        {
            yield return update;
        }
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Throwing(Exception exception)
    {
        await Task.Yield();
        throw exception;
#pragma warning disable CS0162
        yield break;
#pragma warning restore CS0162
    }

    /// <summary>Waits until its token is cancelled (as a stalled HTTP read does), never yielding a chunk.</summary>
    private static async IAsyncEnumerable<ChatResponseUpdate> Silent(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token = default)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, token);
        yield break;
    }

    [Fact]
    public async Task AProviderFailure_IsLoggedOnceAsAWarningWithoutAStackTrace_AndTheRunEndsFailed()
    {
        var (events, logger) = await RunAsync(
            () => Throwing(new LariException(LariErrorCategory.BudgetExceeded, "Provider credits are exhausted.")),
            RuntimeLimits.Default);

        Assert.Single(events, e => e.Type == AgentRunEventType.RunFailed);
        var entry = Assert.Single(logger.Entries, e => e.Level >= LogLevel.Warning);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Null(entry.Exception);
        Assert.Contains("Model stream failed", entry.Text);
        Assert.Contains("RunId=", entry.Text);
        Assert.Contains("Agent=StreamAgent", entry.Text);
        Assert.Contains("Iteration=1", entry.Text);
        Assert.Contains("Category=BudgetExceeded", entry.Text);
    }

    [Fact]
    public async Task ADisabledModule_IsLoggedOnceAsAWarningWithoutAStackTrace_AndTheRunEndsFailed()
    {
        var (events, logger) = await RunAsync(
            () => Throwing(new Lari.AI.Core.Modules.Domain.ModuleNotEnabledException("local-echo")),
            RuntimeLimits.Default);

        Assert.Single(events, e => e.Type == AgentRunEventType.RunFailed);
        var entry = Assert.Single(logger.Entries, e => e.Level >= LogLevel.Warning);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Null(entry.Exception);
    }

    [Fact]
    public async Task AnUnexpectedFailure_IsLoggedOnceAsAnErrorWithTheException()
    {
        var (events, logger) = await RunAsync(
            () => Throwing(new InvalidOperationException("boom")),
            RuntimeLimits.Default);

        Assert.Single(events, e => e.Type == AgentRunEventType.RunFailed);
        var entry = Assert.Single(logger.Entries, e => e.Level >= LogLevel.Warning);
        Assert.Equal(LogLevel.Error, entry.Level);
        Assert.IsType<InvalidOperationException>(entry.Exception);
        Assert.Contains("Model stream failed", entry.Text);
    }

    [Fact]
    public async Task AFailureTheRuntimeLogged_IsMarkedSoTheBackgroundDispatchDoesNotLogItAgain()
    {
        var failure = new LariException(LariErrorCategory.RateLimited, "Slow down.");
        await RunAsync(() => Throwing(failure), RuntimeLimits.Default);

        Assert.True(failure.Data.Contains("lari.logged"));
    }

    [Fact]
    public async Task AStreamThatStaysSilent_EndsTheRunFailedWithARunFailedEvent_AndOneWarning()
    {
        var limits = new RuntimeLimits(
            MaxExecutionDuration: TimeSpan.FromSeconds(30),
            ModelStreamIdleTimeout: TimeSpan.FromMilliseconds(150))
        {
            // One attempt: a repeat of the silent call would log a warning of its own.
            ModelCallRetries = 0
        };

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var (events, logger) = await RunAsync(() => Silent(), limits);
        stopwatch.Stop();

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), $"The run took {stopwatch.Elapsed}.");
        var failed = Assert.Single(events, e => e.Type == AgentRunEventType.RunFailed);
        Assert.Contains("The model did not answer for", failed.Message);
        var entry = Assert.Single(logger.Entries, e => e.Level >= LogLevel.Warning);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Null(entry.Exception);
    }

    [Fact]
    public async Task AStreamThatKeepsYielding_IsNotCutEvenWhenItRunsLongerThanTheIdleTimeout()
    {
        var limits = new RuntimeLimits(
            MaxExecutionDuration: TimeSpan.FromSeconds(30),
            ModelStreamIdleTimeout: TimeSpan.FromMilliseconds(400));

        var (events, logger) = await RunAsync(() => Slow(), limits);

        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.RunFailed);
        Assert.Contains(events, e => e.Type == AgentRunEventType.RunCompleted);
        Assert.DoesNotContain(logger.Entries, e => e.Level >= LogLevel.Warning);

        static async IAsyncEnumerable<ChatResponseUpdate> Slow()
        {
            // Six chunks 150 ms apart: 900 ms in all, longer than the 400 ms idle timeout, but never silent for that long.
            for (var i = 0; i < 6; i++)
            {
                await Task.Delay(150);
                yield return new ChatResponseUpdate(ChatRole.Assistant, "part ");
            }
        }
    }

    [Fact]
    public async Task ZeroIdleTimeout_MeansNoLimit()
    {
        var limits = new RuntimeLimits(MaxExecutionDuration: TimeSpan.FromSeconds(30), ModelStreamIdleTimeout: TimeSpan.Zero);

        var (events, _) = await RunAsync(() => Delayed(), limits);

        Assert.Contains(events, e => e.Type == AgentRunEventType.RunCompleted);

        static async IAsyncEnumerable<ChatResponseUpdate> Delayed()
        {
            await Task.Delay(300);
            yield return new ChatResponseUpdate(ChatRole.Assistant, "late");
        }
    }

    [Fact]
    public async Task AToolCallRejectedForArgumentsTheModelSent_IsLoggedAsAWarningWithoutAStackTrace()
    {
        var registry = new InMemoryAgentRegistry();
        var toolRegistry = new Lari.AI.Runtime.Tools.Infrastructure.InMemory.InMemoryToolRegistry();
        await toolRegistry.RegisterAsync(new PickyTool(), cancellationToken: TestContext.Current.CancellationToken);
        var agent = AgentDefinitions.CreateDefault("PickyAgent", "Desc", "System") with
        {
            Tools = new List<Lari.AI.Core.Tools.Domain.ToolDescriptor> { new("picky", "Rejects its arguments", []) }
        };
        registry.Register(agent);

        var client = new Mock<IChatClient>();
        client
            .SetupSequence(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns(ToolCall())
            .Returns(Text());
        var logger = new RecordingLogger();
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(client.Object),
            toolRegistry: toolRegistry,
            toolInvoker: new Lari.AI.Runtime.Tools.Reflection.ReflectionToolInvoker(toolRegistry),
            logger: logger);

        await runtime
            .RunAsync(new AgentRunRequest(agent.Id, "Go") { TenantId = string.Empty }, cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        var entry = Assert.Single(logger.Entries, e => e.Text.Contains("Tool invocation failed"));
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Null(entry.Exception);
        Assert.Contains("documentId must be a valid UUID", entry.Text);

        static async IAsyncEnumerable<ChatResponseUpdate> ToolCall()
        {
            await Task.Yield();
            yield return new ChatResponseUpdate { Contents = { new FunctionCallContent("call-1", "picky") } };
        }

        static async IAsyncEnumerable<ChatResponseUpdate> Text()
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "done");
        }
    }

    private sealed class PickyTool
    {
        [System.ComponentModel.Description("Rejects its arguments.")]
        [Lari.AI.Core.Tools.Ports.LariTool("picky", Risk = Lari.AI.Core.Tools.Domain.ToolRisk.ReadOnly)]
        public Task<string> RunAsync()
            => throw new ArgumentException("documentId must be a valid UUID");
    }

    private sealed class RecordingLogger : ILogger<InMemoryAgentRuntime>
    {
        public List<(LogLevel Level, string Text, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var fields = state is IEnumerable<KeyValuePair<string, object?>> pairs
                ? string.Join(" ", pairs.Where(pair => pair.Key != "{OriginalFormat}").Select(pair => $"{pair.Key}={pair.Value}"))
                : string.Empty;
            lock (Entries)
            {
                Entries.Add((logLevel, formatter(state, exception) + " | " + fields, exception));
            }
        }
    }
}

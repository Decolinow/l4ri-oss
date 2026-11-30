using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Runtime.Runs.Orchestration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Lari.AI.Runtime.Tests.Runs.Orchestration;

/// <summary>The level of the line written when a dispatched continuation fails: only an unexpected fault is an Error with a stack.</summary>
public sealed class OrchestratorRunContinuationDispatcherLoggingTests
{
    private sealed class FailingOrchestrator(Exception failure) : IAgentRunOrchestrator
    {
        public async IAsyncEnumerable<AgentRunEvent> ProcessRunAsync(
            AgentRunId runId, string tenantId, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            throw failure;
#pragma warning disable CS0162
            yield break;
#pragma warning restore CS0162
        }
    }

    private sealed class CaptureLogger : ILogger<OrchestratorRunContinuationDispatcher>
    {
        private readonly TaskCompletionSource<(LogLevel Level, Exception? Exception)> _first = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<(LogLevel Level, Exception? Exception)> First => _first.Task;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => _first.TrySetResult((logLevel, exception));
    }

    private static async Task<(LogLevel Level, Exception? Exception)> DispatchAsync(Exception failure)
    {
        var services = new ServiceCollection().AddSingleton<IAgentRunOrchestrator>(new FailingOrchestrator(failure)).BuildServiceProvider();
        var logger = new CaptureLogger();

        await new OrchestratorRunContinuationDispatcher(services, logger).DispatchAsync(AgentRunId.Create(), "t1", TestContext.Current.CancellationToken);

        return await logger.First.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ACancellationShapedFailure_IsAWarningNotInformation()
    {
        // No token is available in the dispatcher: an HttpClient timeout is a TaskCanceledException too, and the run still ends Failed.
        var (level, exception) = await DispatchAsync(new TaskCanceledException());

        Assert.Equal(LogLevel.Warning, level);
        Assert.Null(exception);
    }

    [Theory]
    [InlineData(LariErrorCategory.RateLimited)]
    [InlineData(LariErrorCategory.BudgetExceeded)]
    public async Task AnOperationalFailure_IsAWarningWithoutAStackTrace(LariErrorCategory category)
    {
        var (level, exception) = await DispatchAsync(new LariException(category, "refused"));

        Assert.Equal(LogLevel.Warning, level);
        Assert.Null(exception);
    }

    [Fact]
    public async Task ADisabledModule_IsAWarningWithoutAStackTrace()
    {
        var (level, exception) = await DispatchAsync(new ModuleNotEnabledException("rag"));

        Assert.Equal(LogLevel.Warning, level);
        Assert.Null(exception);
    }

    [Fact]
    public async Task AnUnexpectedFault_IsStillAnErrorWithTheException()
    {
        var failure = new InvalidOperationException("bug");

        var (level, exception) = await DispatchAsync(failure);

        Assert.Equal(LogLevel.Error, level);
        Assert.Same(failure, exception);
    }

    [Fact]
    public async Task AFailureTheRuntimeAlreadyLogged_IsOnlyADebugLine()
    {
        var failure = new InvalidOperationException("provider said no");
        failure.Data["lari.logged"] = true;

        var (level, exception) = await DispatchAsync(failure);

        Assert.Equal(LogLevel.Debug, level);
        Assert.Null(exception);
    }
}

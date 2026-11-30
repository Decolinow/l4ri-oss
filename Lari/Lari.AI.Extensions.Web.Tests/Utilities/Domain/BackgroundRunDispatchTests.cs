using Lari.AI.Api.Controllers;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Orchestration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Utilities.Domain;

public class BackgroundRunDispatchTests
{
    private const string Tenant = "tenant-1";

    [Fact]
    public async Task WhenTheOrchestratorThrows_ARunningRunEndsFailedWithOneRunFailedEvent()
    {
        var runStore = new InMemoryRunStore();
        var eventBus = new InMemoryRunEventBus();
        var runId = await CreateRunAsync(runStore, AgentRunState.Running);
        await eventBus.PublishAsync(
            new AgentRunEvent(AgentRunEventType.RunStarted, "started", DateTimeOffset.UtcNow)
            { RunId = runId, TenantId = Tenant, Sequence = 2 },
            TestContext.Current.CancellationToken);

        await BackgroundRunDispatch.RunAsync(
            ThrowingOrchestrator("boom"), runStore, eventBus, NullLogger.Instance, runId, Tenant);

        var run = await runStore.GetAsync(runId, Tenant, TestContext.Current.CancellationToken);
        Assert.Equal(AgentRunState.Failed, run!.State);
        Assert.Equal("boom", run.ErrorMessage);
        var failed = Assert.Single(await ReadEventsAsync(eventBus, runId), e => e.Type == AgentRunEventType.RunFailed);
        Assert.Equal(3, failed.Sequence);
        Assert.Equal(Tenant, failed.TenantId);
    }

    [Fact]
    public async Task WhenTheRunIsAlreadyTerminal_NothingIsWritten()
    {
        var runStore = new InMemoryRunStore();
        var eventBus = new InMemoryRunEventBus();
        var runId = await CreateRunAsync(runStore, AgentRunState.Completed);

        await BackgroundRunDispatch.RunAsync(
            ThrowingOrchestrator("late"), runStore, eventBus, NullLogger.Instance, runId, Tenant);

        Assert.Equal(AgentRunState.Completed, (await runStore.GetAsync(runId, Tenant, TestContext.Current.CancellationToken))!.State);
        Assert.Empty(await ReadEventsAsync(eventBus, runId));
    }

    [Fact]
    public async Task WhenTheRunIsWaitingForApproval_NothingIsWritten()
    {
        var runStore = new InMemoryRunStore();
        var eventBus = new InMemoryRunEventBus();
        var runId = await CreateRunAsync(runStore, AgentRunState.WaitingForApproval);

        await BackgroundRunDispatch.RunAsync(
            ThrowingOrchestrator("refused"), runStore, eventBus, NullLogger.Instance, runId, Tenant);

        Assert.Equal(AgentRunState.WaitingForApproval, (await runStore.GetAsync(runId, Tenant, TestContext.Current.CancellationToken))!.State);
        Assert.Empty(await ReadEventsAsync(eventBus, runId));
    }

    [Fact]
    public async Task WhenTheFallbackItselfFails_TheExceptionDoesNotEscape()
    {
        // The dispatch runs in a discarded task: an exception that escaped it would be lost.
        var runStore = new Mock<Lari.AI.Core.Runs.Ports.IRunStore>();
        runStore
            .Setup(store => store.GetAsync(It.IsAny<AgentRunId>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("store down"));

        await BackgroundRunDispatch.RunAsync(
            ThrowingOrchestrator("boom"),
            runStore.Object,
            new InMemoryRunEventBus(),
            NullLogger.Instance,
            AgentRunId.Create(),
            Tenant);
    }

    [Fact]
    public async Task AnExceptionTheRuntimeAlreadyLogged_IsNotLoggedAgainAsAnError()
    {
        var runStore = new InMemoryRunStore();
        var eventBus = new InMemoryRunEventBus();
        var runId = await CreateRunAsync(runStore, AgentRunState.WaitingForApproval);
        var logger = new LevelLogger();
        var orchestrator = new Mock<IAgentRunOrchestrator>();
        orchestrator
            .Setup(o => o.ProcessRunAsync(It.IsAny<AgentRunId>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(() => ThrowException(MarkLogged(new InvalidOperationException("provider said no"))));

        await BackgroundRunDispatch.RunAsync(orchestrator.Object, runStore, eventBus, logger, runId, Tenant);

        Assert.DoesNotContain(logger.Levels, level => level >= LogLevel.Warning);
    }

    [Fact]
    public async Task AFailureOutsideTheRuntime_IsStillLoggedAsAnErrorWithTheException()
    {
        var runStore = new InMemoryRunStore();
        var runId = await CreateRunAsync(runStore, AgentRunState.Running);
        var logger = new LevelLogger();

        await BackgroundRunDispatch.RunAsync(ThrowingOrchestrator("boom"), runStore, new InMemoryRunEventBus(), logger, runId, Tenant);

        Assert.Contains(logger.Levels, level => level == LogLevel.Error);
    }

    public static TheoryData<Exception, LogLevel> ExpectedOutcomes => new()
    {
        { new OperationCanceledException("stopped"), LogLevel.Warning },
        { new Lari.AI.Core.Modules.Domain.ModuleNotEnabledException("rag"), LogLevel.Warning },
        { new Lari.AI.Core.Shared.Errors.LariException(Lari.AI.Core.Shared.Errors.LariErrorCategory.RateLimited, "slow down"), LogLevel.Warning },
        { new Lari.AI.Core.Shared.Errors.LariException(Lari.AI.Core.Shared.Errors.LariErrorCategory.BudgetExceeded, "over budget"), LogLevel.Warning },
    };

    [Theory]
    [MemberData(nameof(ExpectedOutcomes))]
    public async Task AnExpectedOutcome_IsNotLoggedAsAnErrorWithAStackTrace(Exception failure, LogLevel expected)
    {
        var runStore = new InMemoryRunStore();
        var runId = await CreateRunAsync(runStore, AgentRunState.Running);
        var logger = new LevelLogger();
        var orchestrator = new Mock<IAgentRunOrchestrator>();
        orchestrator
            .Setup(o => o.ProcessRunAsync(It.IsAny<AgentRunId>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(() => ThrowException(failure));

        await BackgroundRunDispatch.RunAsync(orchestrator.Object, runStore, new InMemoryRunEventBus(), logger, runId, Tenant);

        Assert.DoesNotContain(logger.Levels, level => level >= LogLevel.Error);
        Assert.Contains(logger.Levels, level => level == expected);
        Assert.All(logger.Exceptions, exception => Assert.Null(exception)); // no stack trace
        // The run still ends as before: the level is the only change.
        Assert.Equal(AgentRunState.Failed, (await runStore.GetAsync(runId, Tenant, TestContext.Current.CancellationToken))!.State);
    }

    private static Exception MarkLogged(Exception exception)
    {
        exception.Data["lari.logged"] = true;
        return exception;
    }

    private static async IAsyncEnumerable<AgentRunEvent> ThrowException(Exception exception)
    {
        await Task.Yield();
        throw exception;
#pragma warning disable CS0162
        yield break;
#pragma warning restore CS0162
    }

    private sealed class LevelLogger : ILogger
    {
        public List<LogLevel> Levels { get; } = [];

        public List<Exception?> Exceptions { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Levels.Add(logLevel);
            Exceptions.Add(exception);
        }
    }

    private static async Task<AgentRunId> CreateRunAsync(InMemoryRunStore runStore, AgentRunState state)
    {
        var runId = AgentRunId.Create();
        await runStore.CreateAsync(
            new AgentRun(
                runId,
                new AgentId(Guid.NewGuid()),
                new AgentVersionId(Guid.NewGuid()),
                AgentRunState.Created,
                "input",
                Tenant,
                DateTimeOffset.UtcNow),
            TestContext.Current.CancellationToken);
        AgentRunState[] path = state switch
        {
            AgentRunState.Created => [],
            AgentRunState.WaitingForApproval => [AgentRunState.Queued, AgentRunState.Running, AgentRunState.WaitingForApproval],
            _ => [AgentRunState.Queued, AgentRunState.Running, state]
        };
        foreach (var step in path)
        {
            await runStore.UpdateStateAsync(runId, step, TestContext.Current.CancellationToken);
        }

        return runId;
    }

    private static async Task<List<AgentRunEvent>> ReadEventsAsync(InMemoryRunEventBus eventBus, AgentRunId runId)
    {
        var events = new List<AgentRunEvent>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        try
        {
            await foreach (var runEvent in eventBus.SubscribeAsync(runId, cancellationToken: timeout.Token))
            {
                events.Add(runEvent);
            }
        }
        catch (OperationCanceledException)
        {
            // The subscription stays open; the timeout ends the read once the stored events were delivered.
        }

        return events;
    }

    private static IAgentRunOrchestrator ThrowingOrchestrator(string message)
    {
        var orchestrator = new Mock<IAgentRunOrchestrator>();
        orchestrator
            .Setup(o => o.ProcessRunAsync(It.IsAny<AgentRunId>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(() => Throw(message));
        return orchestrator.Object;
    }

    private static async IAsyncEnumerable<AgentRunEvent> Throw(string message)
    {
        await Task.Yield();
        throw new InvalidOperationException(message);
#pragma warning disable CS0162
        yield break;
#pragma warning restore CS0162
    }
}

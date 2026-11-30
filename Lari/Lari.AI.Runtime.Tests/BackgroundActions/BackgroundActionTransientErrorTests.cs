using Lari.AI.Core.BackgroundActions.Domain;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.BackgroundActions;
using Lari.AI.Runtime.Identity.Authorization;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Application;
using Lari.AI.Runtime.Tools.Pipeline;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.BackgroundActions;

/// <summary>
/// An infrastructure error before the tool starts (revalidation lookups, the step store) is retried with backoff and never ends the
/// action as a failure while attempts remain; an error after the tool may have started never repeats the call.
/// </summary>
public class BackgroundActionTransientErrorTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static BackgroundHarness Harness()
    {
        var harness = new BackgroundHarness();
        harness.AddTool("send_email");
        return harness;
    }

    private static void TenantLookupFailsTimes(BackgroundHarness h, int failures)
    {
        var calls = 0;
        h.Tenants.Setup(t => t.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<string, CancellationToken>((id, _) => ++calls <= failures
                ? throw new InvalidOperationException("The tenant store is down.")
                : ValueTask.FromResult<Tenant?>(new Tenant(id, id, TenantStatus.Active, false, BackgroundHarness.Start, BackgroundHarness.Start)));
    }

    [Fact]
    public async Task AFlakyRevalidationDependency_RequeuesWithBackoff_AndTheNextAttemptRuns()
    {
        var h = Harness();
        TenantLookupFailsTimes(h, 1);
        var action = await h.RequestApprovedAsync();

        await h.Executor.ProcessAvailableAsync(Ct);

        var waiting = await h.ReloadAsync(action);
        Assert.Equal(BackgroundActionStatus.Approved, waiting.Status);
        Assert.Equal(1, waiting.Attempts);
        Assert.Equal("executor_error", waiting.ErrorCode);
        Assert.NotNull(waiting.NextAttemptAt);
        Assert.True(waiting.NextAttemptAt > h.Clock.GetUtcNow());
        Assert.Equal(0, h.Invoker.CountFor("send_email"));

        // Not due yet: nothing is claimed.
        Assert.Equal(0, await h.Executor.ProcessAvailableAsync(Ct));

        h.Clock.Advance(TimeSpan.FromMinutes(1));
        await h.Executor.ProcessAvailableAsync(Ct);

        var done = await h.ReloadAsync(action);
        Assert.Equal(BackgroundActionStatus.Succeeded, done.Status);
        Assert.Equal(2, done.Attempts);
        Assert.Equal(1, h.Invoker.CountFor("send_email"));
    }

    [Fact]
    public async Task ADependencyThatStaysDown_EndsAsFailedOnlyWhenTheAttemptsRunOut()
    {
        var h = Harness();
        TenantLookupFailsTimes(h, int.MaxValue);
        var action = await h.RequestApprovedAsync();

        for (var attempt = 1; attempt <= h.Options.MaxAttempts; attempt++)
        {
            await h.Executor.ProcessAvailableAsync(Ct);
            var state = await h.ReloadAsync(action);
            Assert.Equal(attempt, state.Attempts);
            Assert.Equal(attempt < h.Options.MaxAttempts ? BackgroundActionStatus.Approved : BackgroundActionStatus.Failed, state.Status);
            h.Clock.Advance(TimeSpan.FromHours(1));
        }

        var failed = await h.ReloadAsync(action);
        Assert.Equal("executor_error", failed.ErrorCode);
        Assert.Equal(0, h.Invoker.CountFor("send_email"));
    }

    private sealed class FailingStepStore(bool failBegin, bool failComplete) : IRunStepIdempotencyStore
    {
        private readonly InMemoryRunStepIdempotencyStore _inner = new();
        private int _begins;

        public int Begins => _begins;

        public ValueTask<bool> TryBeginAsync(AgentRunId runId, string stepType, string stepKey, CancellationToken cancellationToken = default)
        {
            if (failBegin && Interlocked.Increment(ref _begins) == 1)
            {
                throw new InvalidOperationException("The step store is down.");
            }

            return _inner.TryBeginAsync(runId, stepType, stepKey, cancellationToken);
        }

        public ValueTask CompleteAsync(AgentRunId runId, string stepType, string stepKey, string response, bool isError, CancellationToken cancellationToken = default)
            => failComplete ? throw new InvalidOperationException("The step store is down.") : _inner.CompleteAsync(runId, stepType, stepKey, response, isError, cancellationToken);

        public ValueTask<int> RemoveExpiredAsync(DateTimeOffset completedBefore, CancellationToken cancellationToken = default)
            => _inner.RemoveExpiredAsync(completedBefore, cancellationToken);

        public ValueTask<RunStepIdempotencyRecord?> GetAsync(AgentRunId runId, string stepType, string stepKey, CancellationToken cancellationToken = default)
            => _inner.GetAsync(runId, stepType, stepKey, cancellationToken);
    }

    private static BackgroundActionExecutor ExecutorWith(BackgroundHarness h, IRunStepIdempotencyStore steps)
        => new(
            h.Store,
            h.Notifier,
            h.Options,
            new DefaultToolCallPipeline(
                h.Invoker,
                h.Registry,
                new DefaultAuthorizationService(h.Access.Object),
                steps,
                new DefaultToolOutputMaterializer(),
                RuntimeLimits.Default,
                h.Clock),
            h.Registry,
            h.Agents,
            new DefaultAgentAccessPolicy(),
            h.Tenants.Object,
            h.Budgets.Object,
            h.Encryption,
            h.Clock);

    [Fact]
    public async Task AStepStoreThatFailsToBegin_RequeuesWithoutRunningTheTool()
    {
        var h = Harness();
        var steps = new FailingStepStore(failBegin: true, failComplete: false);
        var executor = ExecutorWith(h, steps);
        var action = await h.RequestApprovedAsync();

        await executor.ProcessAvailableAsync(Ct);

        var waiting = await h.ReloadAsync(action);
        Assert.Equal(BackgroundActionStatus.Approved, waiting.Status);
        Assert.Equal(0, h.Invoker.CountFor("send_email"));

        h.Clock.Advance(TimeSpan.FromMinutes(1));
        await executor.ProcessAvailableAsync(Ct);

        Assert.Equal(BackgroundActionStatus.Succeeded, (await h.ReloadAsync(action)).Status);
        Assert.Equal(1, h.Invoker.CountFor("send_email"));
    }

    [Fact]
    public async Task AnErrorAfterTheToolRan_IsTerminalAndTheToolIsNeverRunAgain()
    {
        var h = Harness();
        var executor = ExecutorWith(h, new FailingStepStore(failBegin: false, failComplete: true));
        var action = await h.RequestApprovedAsync();

        await executor.ProcessAvailableAsync(Ct);

        var failed = await h.ReloadAsync(action);
        Assert.Equal(BackgroundActionStatus.Failed, failed.Status);
        Assert.Equal("executor_error", failed.ErrorCode);
        Assert.Equal(1, h.Invoker.CountFor("send_email"));

        h.Clock.Advance(TimeSpan.FromHours(1));
        await executor.ProcessAvailableAsync(Ct);
        Assert.Equal(1, h.Invoker.CountFor("send_email"));
    }
}

using System.Diagnostics.Metrics;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Observability.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Orchestration;
using Lari.AI.Runtime.Tests.Agents.Execution.Domain;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Runs.Orchestration;

/// <summary>
/// The <c>cancelled_by_system</c> reason of <c>lari.agent.run_failures</c>: counted when the host's own token cancels a run and nobody asked
/// for it in the cancellation store; never for a cancel request of a person, a delegated child's event or a run the host did not cancel.
/// </summary>
[Collection(RuntimeTelemetryCollection.Name)]
public sealed class RunCancellationOriginTests
{
    private static MeterListener Listen(List<string> reasons)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == LariDiagnostics.ServiceName && instrument.Name == "lari.agent.run_failures") l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == "reason") lock (reasons) reasons.Add(tag.Value?.ToString() ?? string.Empty);
            }
        });
        listener.Start();
        return listener;
    }

    private static AgentRun CreateRun()
    {
        var agent = AgentDefinitions.CreateDefault("agent", "description");
        return new AgentRun(AgentRunId.Create(), agent.Id, agent.VersionId, AgentRunState.Created, "input", "tenant-1", DateTimeOffset.UtcNow);
    }

    private static async IAsyncEnumerable<AgentRunEvent> CancelledAfterAsync(Action beforeTerminal, AgentRunEvent terminal)
    {
        beforeTerminal();
        yield return terminal;
        await Task.Yield();
    }

    private static async Task<List<string>> ProcessAsync(bool hostCancels, bool personAsked, Func<AgentRunId, AgentRunEvent> terminal)
    {
        var reasons = new List<string>();
        using var listener = Listen(reasons);
        var run = CreateRun();
        var runStore = new Mock<IRunStore>();
        runStore.Setup(store => store.GetAsync(run.Id, string.Empty, It.IsAny<CancellationToken>())).ReturnsAsync(run);
        var cancellationStore = new InMemoryRunCancellationStore();
        if (personAsked) await cancellationStore.RequestCancellationAsync(run.Id, TestContext.Current.CancellationToken);
        using var host = new CancellationTokenSource();
        var runtime = new Mock<IAgentRuntime>();
        runtime
            .Setup(service => service.RunAsync(It.IsAny<AgentRunRequest>(), It.IsAny<CancellationToken>()))
            .Returns(CancelledAfterAsync(() => { if (hostCancels) host.Cancel(); }, terminal(run.Id)));

        await new SingleNodeAgentRunOrchestrator(
                runtime.Object,
                runStore.Object,
                cancellationStore: cancellationStore,
                cancellationPollInterval: TimeSpan.FromMinutes(1))
            .ProcessRunAsync(run.Id, string.Empty, cancellationToken: host.Token)
            .ToListAsync(cancellationToken: TestContext.Current.CancellationToken);
        listener.RecordObservableInstruments();
        return reasons;
    }

    private static AgentRunEvent Cancelled(AgentRunId runId) =>
        new(AgentRunEventType.RunCancelled, "Run cancelled.", DateTimeOffset.UtcNow) { RunId = runId, Sequence = 1 };

    [Fact]
    public async Task ACancellationThroughTheHostsTokenWithoutACancelRequestIsCountedAsCancelledBySystem()
        => Assert.Equal([RunFailureReasons.CancelledBySystem], await ProcessAsync(hostCancels: true, personAsked: false, Cancelled));

    [Fact]
    public async Task ACancelRequestOfAPersonIsNeverCountedEvenWhenTheHostTokenIsCancelledToo()
        => Assert.Empty(await ProcessAsync(hostCancels: true, personAsked: true, Cancelled));

    [Fact]
    public async Task ACancellationThatTheHostDidNotCauseIsNotCounted()
        => Assert.Empty(await ProcessAsync(hostCancels: false, personAsked: false, Cancelled));

    [Fact]
    public async Task TheCancelledEventOfADelegatedChildIsNotCounted()
        => Assert.Empty(await ProcessAsync(
            hostCancels: true,
            personAsked: false,
            runId => Cancelled(runId) with { SourceRunId = AgentRunId.Create() }));

    [Fact]
    public async Task OtherTerminalEventsAreNotCountedHere()
        => Assert.Empty(await ProcessAsync(
            hostCancels: true,
            personAsked: false,
            runId => new AgentRunEvent(AgentRunEventType.RunFailed, "failed", DateTimeOffset.UtcNow) { RunId = runId, Sequence = 1 }));

    [Fact]
    public async Task AStoreThatCannotAnswerMeansTheOriginIsUnknownAndNothingIsCounted()
    {
        var reasons = new List<string>();
        using var listener = Listen(reasons);
        var store = new Mock<IRunCancellationStore>();
        store.Setup(s => s.IsCancellationRequestedAsync(It.IsAny<AgentRunId>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("store down"));
        var runId = AgentRunId.Create();
        using var host = new CancellationTokenSource();
        host.Cancel();

        await RunCancellationOrigin.RecordIfCausedBySystemAsync(Cancelled(runId), runId, host.Token, store.Object);

        Assert.Empty(reasons);
    }
}

using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Runs.Domain;

namespace Lari.AI.Channels.Grpc.Tests.Infrastructure;

/// <summary>
/// Deterministic in-memory <see cref="IAgentRuntime"/> for tests. Emits the
/// configured event sequence and records the last run request.
/// </summary>
public sealed class FakeAgentRuntime : IAgentRuntime
{
    private readonly Func<AgentRunRequest, IAsyncEnumerable<AgentRunEvent>> _factory;

    public FakeAgentRuntime(Func<AgentRunRequest, IAsyncEnumerable<AgentRunEvent>> factory)
    {
        _factory = factory;
    }

    public AgentRunRequest? LastRequest { get; private set; }

    public IAsyncEnumerable<AgentRunEvent> RunAsync(
        AgentRunRequest request,
        CancellationToken cancellationToken = default)
    {
        LastRequest = request;
        return _factory(request);
    }

    public IAsyncEnumerable<AgentRunEvent> ResumeAsync(
        AgentRunId runId, string tenantId,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task ApproveToolAsync(
        AgentRunId runId, string tenantId,
        string toolCallId,
        string? decidedBy = null,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task RejectToolAsync(
        AgentRunId runId, string tenantId,
        string toolCallId,
        string? reason = null,
        string? decidedBy = null,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public static IAsyncEnumerable<AgentRunEvent> Sequence(params AgentRunEvent[] events)
        => Enumerate(events);

    public static AgentRunEvent OutputDelta(string text, AgentRunId runId)
        => new(AgentRunEventType.OutputDeltaProduced, text, Timestamp) { RunId = runId };

    public static AgentRunEvent Completed(AgentRunId runId)
        => new(AgentRunEventType.RunCompleted, "Run completed.", Timestamp) { RunId = runId };

    public static AgentRunEvent Failed(AgentRunId runId, string reason)
        => new(AgentRunEventType.RunFailed, reason, Timestamp) { RunId = runId };

    public static AgentRunEvent Cancelled(AgentRunId runId, string reason)
        => new(AgentRunEventType.RunCancelled, reason, Timestamp) { RunId = runId };

    public static AgentRunEvent BudgetExceeded(AgentRunId runId, string reason)
        => new(AgentRunEventType.BudgetExceeded, reason, Timestamp) { RunId = runId };

    public static AgentRunEvent ContextLimitExceeded(AgentRunId runId, string reason)
        => new(AgentRunEventType.ContextLimitExceeded, reason, Timestamp) { RunId = runId };

    public static AgentRunEvent ToolAuthorizationDenied(AgentRunId runId, string reason)
        => new(AgentRunEventType.ToolAuthorizationDenied, reason, Timestamp) { RunId = runId };

    public static AgentRunEvent ApprovalRequested(AgentRunId runId, string reason)
        => new(AgentRunEventType.ApprovalRequested, reason, Timestamp) { RunId = runId };

    private static readonly DateTimeOffset Timestamp = DateTimeOffset.Parse("2026-08-01T00:00:00Z");

    private static async IAsyncEnumerable<AgentRunEvent> Enumerate(AgentRunEvent[] events)
    {
        foreach (var @event in events)
        {
            yield return @event;
        }

        await Task.CompletedTask;
    }
}

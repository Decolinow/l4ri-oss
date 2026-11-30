using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Runs.Domain;

namespace Lari.AI.Channels.WhatsApp.Tests.Application.Fakes;

/// <summary>
/// Deterministic in-memory <see cref="IAgentRuntime"/> for tests. Emits the
/// configured event sequence, forwards the cancellation token to the factory
/// (so timeout tests can observe it), and records the last run request.
/// </summary>
public sealed class FakeAgentRuntime : IAgentRuntime
{
    private readonly Func<AgentRunRequest, CancellationToken, IAsyncEnumerable<AgentRunEvent>> _factory;

    public FakeAgentRuntime(Func<AgentRunRequest, CancellationToken, IAsyncEnumerable<AgentRunEvent>> factory)
    {
        _factory = factory;
    }

    public AgentRunRequest? LastRequest { get; private set; }

    public IAsyncEnumerable<AgentRunEvent> RunAsync(
        AgentRunRequest request,
        CancellationToken cancellationToken = default)
    {
        LastRequest = request;
        return _factory(request, cancellationToken);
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

    public static IAsyncEnumerable<AgentRunEvent> Output(params string[] deltas)
        => Enumerate(deltas
            .Select(text => new AgentRunEvent(
                AgentRunEventType.OutputDeltaProduced,
                text,
                Timestamp))
            .Append(new AgentRunEvent(
                AgentRunEventType.RunCompleted,
                "Run completed.",
                Timestamp))
            .ToArray());

    public static IAsyncEnumerable<AgentRunEvent> NoOutput()
        => Enumerate([new AgentRunEvent(AgentRunEventType.RunCompleted, "Run completed.", Timestamp)]);

    public static IAsyncEnumerable<AgentRunEvent> Failed(string reason)
        => Enumerate([new AgentRunEvent(AgentRunEventType.RunFailed, reason, Timestamp)]);

    public static IAsyncEnumerable<AgentRunEvent> ContextLimitExceeded(string reason)
        => Enumerate([new AgentRunEvent(AgentRunEventType.ContextLimitExceeded, reason, Timestamp)]);

    public static IAsyncEnumerable<AgentRunEvent> ApprovalRequired()
        => Enumerate([
            new AgentRunEvent(AgentRunEventType.ApprovalRequested, "Approval required.", Timestamp),
            new AgentRunEvent(AgentRunEventType.RunCompleted, "Run completed.", Timestamp),
        ]);

    public static IAsyncEnumerable<AgentRunEvent> ToolError()
        => Enumerate([
            ToolErrorEvent(),
            new AgentRunEvent(AgentRunEventType.RunCompleted, "Run completed.", Timestamp),
        ]);

    public static IAsyncEnumerable<AgentRunEvent> ToolErrorWithOutput(string output)
        => Enumerate([
            ToolErrorEvent(),
            new AgentRunEvent(AgentRunEventType.OutputDeltaProduced, output, Timestamp),
            new AgentRunEvent(AgentRunEventType.RunCompleted, "Run completed.", Timestamp),
        ]);

    private static AgentRunEvent ToolErrorEvent()
        => new(
            AgentRunEventType.ToolCallCompleted,
            "Tool 'lookup' (call_1) failed: boom",
            Timestamp)
        {
            Data = new
            {
                toolCallId = "call_1",
                toolName = "lookup",
                error = "boom",
                isError = true,
            },
        };

    private static readonly DateTimeOffset Timestamp =
        DateTimeOffset.Parse("2026-08-01T00:00:00Z");

    private static async IAsyncEnumerable<AgentRunEvent> Enumerate(AgentRunEvent[] events)
    {
        foreach (var @event in events)
        {
            yield return @event;
        }

        await Task.CompletedTask;
    }
}

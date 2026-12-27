using System.Text.Json;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Webhooks;

/// <summary>
/// Turns the run events a tenant's webhooks can subscribe to into webhook events: <c>run.completed</c> and <c>run.failed</c> for a top-level
/// run, and <c>approval.requested</c> for a tool call that waits for a person. The payload is minimal and never carries a message, the
/// arguments of a tool call, a user id or an e-mail address: only ids, the agent name, the tool name and a stable failure code. A failure of
/// the webhook service is logged and never changes the run.
/// </summary>
public sealed class RunWebhookPublisher
{
    /// <summary>The event type of a run that completed.</summary>
    public const string RunCompleted = "run.completed";

    /// <summary>The event type of a run that failed.</summary>
    public const string RunFailed = "run.failed";

    /// <summary>The event type of a tool call that needs an approval.</summary>
    public const string ApprovalRequested = "approval.requested";

    private readonly WebhookService _webhooks;
    private readonly ILogger? _logger;
    private readonly IApprovalRequestedObserver[] _approvalObservers;

    /// <summary>Creates the publisher.</summary>
    public RunWebhookPublisher(
        WebhookService webhooks,
        ILogger<RunWebhookPublisher>? logger = null,
        IEnumerable<IApprovalRequestedObserver>? approvalObservers = null)
    {
        _approvalObservers = approvalObservers?.ToArray() ?? [];
        _webhooks = webhooks ?? throw new ArgumentNullException(nameof(webhooks));
        _logger = logger;
    }

    /// <summary>The webhook event type of a run event, or null when the event is not one a webhook can subscribe to.</summary>
    public static string? EventTypeOf(AgentRunEvent runEvent)
    {
        ArgumentNullException.ThrowIfNull(runEvent);
        return runEvent.Type switch
        {
            AgentRunEventType.RunCompleted when runEvent.ParentRunId is null => RunCompleted,
            AgentRunEventType.RunFailed when runEvent.ParentRunId is null => RunFailed,
            AgentRunEventType.ApprovalRequested => ApprovalRequested,
            _ => null
        };
    }

    /// <summary>The payload of the webhook event for a run event; null when <see cref="EventTypeOf"/> is null.</summary>
    public static object? PayloadOf(AgentRunEvent runEvent)
    {
        var type = EventTypeOf(runEvent);
        if (type is null)
        {
            return null;
        }

        var run = new Dictionary<string, object?>
        {
            ["runId"] = runEvent.RunId.Value,
            ["rootRunId"] = (runEvent.RootRunId ?? runEvent.RunId).Value,
            ["sessionId"] = runEvent.SessionId,
            ["agentName"] = runEvent.AgentName,
            ["occurredAt"] = runEvent.Timestamp
        };
        if (type == RunFailed)
        {
            run["error"] = new { kind = runEvent.Error?.Kind ?? "InternalError", retryable = runEvent.Error?.Retryable ?? false };
        }
        else if (type == ApprovalRequested)
        {
            var data = Read(runEvent.Data);
            run["toolCallId"] = StringOf(data, "toolCallId");
            run["toolName"] = StringOf(data, "toolName");
            run["risk"] = StringOf(data, "risk");
        }

        return run;
    }

    /// <summary>Queues the webhook event of a published run event, when it has one and the tenant has a subscription that wants it.</summary>
    public async ValueTask PublishAsync(AgentRunEvent runEvent, CancellationToken cancellationToken = default)
    {
        if (runEvent.Type == AgentRunEventType.ApprovalRequested)
        {
            foreach (var observer in _approvalObservers)
            {
                try
                {
                    await observer.OnRequestedAsync(runEvent, cancellationToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    _logger?.LogWarning(exception, "An observer of approval requests failed.");
                }
            }
        }

        try
        {
            if (EventTypeOf(runEvent) is not { } type || string.IsNullOrWhiteSpace(runEvent.TenantId))
            {
                return;
            }

            await _webhooks.PublishAsync(
                runEvent.TenantId, type, PayloadOf(runEvent), "evt_" + runEvent.EventId.ToString("N"), cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger?.LogWarning(exception, "The webhook event for run event {EventType} could not be queued.", runEvent.Type);
        }
    }

    private static JsonElement? Read(object? data)
    {
        if (data is null)
        {
            return null;
        }

        try
        {
            return JsonSerializer.SerializeToElement(data);
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException)
        {
            return null;
        }
    }

    private static string? StringOf(JsonElement? data, string name)
        => data is { ValueKind: JsonValueKind.Object } element && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}

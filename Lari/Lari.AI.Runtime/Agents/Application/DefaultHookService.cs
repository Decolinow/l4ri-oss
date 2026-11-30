using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using System.Collections.Concurrent;
using System.Diagnostics;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lari.AI.Runtime.Agents.Application;

/// <summary>
/// Runs the global hooks and the agent's own hooks for each run event. A hook with a <c>Condition</c> runs only
/// when the condition (see <see cref="HookConditionEvaluator"/>) matches the event; an empty condition matches
/// every event of the hook's type. A condition that does not parse fails closed: the hook is skipped and a warning
/// is logged, other hooks and the run are unaffected.
/// </summary>
public sealed class DefaultHookService : IHookService
{
    private const int MaxCachedConditions = 256;
    private const int MaxErrorSummaryLength = 200;
    private const string HookOutcomeCompleted = "completed";
    private const string HookOutcomeFailed = "failed";
    private const string HookOutcomeCancelled = "cancelled";

    private readonly List<AgentHookDefinition> _globalHooks = new();
    private readonly IHookExecutor _executor;
    private readonly ILogger<DefaultHookService> _logger;
    private readonly ConcurrentDictionary<string, ParsedCondition> _conditions = new(StringComparer.Ordinal);

    /// <summary>Creates the service that runs hooks with the executor.</summary>
    public DefaultHookService(IHookExecutor executor, ILogger<DefaultHookService>? logger = null)
    {
        _executor = executor;
        _logger = logger ?? NullLogger<DefaultHookService>.Instance;
    }

    /// <exception cref="ArgumentException">The hook's condition is not valid.</exception>
    public void RegisterGlobalHook(AgentHookDefinition hook)
    {
        ArgumentNullException.ThrowIfNull(hook);
        if (HookConditionEvaluator.Validate(hook.Condition) is { } error)
        {
            throw new ArgumentException($"Hook '{hook.Name}' has an invalid condition. {error}", nameof(hook));
        }

        _globalHooks.Add(hook);
    }

    /// <inheritdoc />
    public Task ProcessEventAsync(AgentExecutionContext context, AgentRunEvent @event, CancellationToken cancellationToken = default)
        => ProcessEventAsync(context, @event, null, cancellationToken);

    /// <inheritdoc />
    public async Task ProcessEventAsync(
        AgentExecutionContext context,
        AgentRunEvent @event,
        IHookRunEventSink? sink,
        CancellationToken cancellationToken = default)
    {
        // The events that report a hook never run hooks: a hook must not be able to trigger itself through its own events.
        if (IsHookEvent(@event.Type))
        {
            return;
        }

        // 1. Process Global Hooks
        foreach (var hook in _globalHooks.Where(h => h.IsEnabled && h.EventType == @event.Type))
        {
            if (EvaluateCondition(hook, @event))
            {
                await ExecuteHookAsync(hook, "global", context, @event, sink, cancellationToken);
            }
        }

        // 2. Process Agent-specific Hooks
        foreach (var hook in context.Agent.Hooks.Where(h => h.IsEnabled && h.EventType == @event.Type))
        {
            if (EvaluateCondition(hook, @event))
            {
                await ExecuteHookAsync(hook, "agent", context, @event, sink, cancellationToken);
            }
        }
    }

    /// <summary>True for the run events that report a hook's own execution.</summary>
    public static bool IsHookEvent(AgentRunEventType type)
        => type is AgentRunEventType.HookStarted or AgentRunEventType.HookCompleted or AgentRunEventType.HookFailed;

    /// <summary>
    /// Runs one hook and reports it as run events: <c>HookStarted</c> before, then <c>HookCompleted</c> or <c>HookFailed</c> (also
    /// counted in <c>lari.hook.executions</c>). A hook that fails (a refused command, a tool error, an approval requirement) is logged
    /// by name and skipped, so the other hooks on the event still run. Cancellation, including the hook time limit, still ends the
    /// whole pass, after the hook is reported as <c>HookFailed</c> with the outcome <c>cancelled</c>. Reporting never changes the
    /// hook's result and carries no command text, no tool arguments and no raw error text.
    /// </summary>
    private async Task ExecuteHookAsync(
        AgentHookDefinition hook,
        string scope,
        AgentExecutionContext context,
        AgentRunEvent @event,
        IHookRunEventSink? sink,
        CancellationToken cancellationToken)
    {
        var actionType = hook.Action.Type.ToString();
        var triggerType = @event.Type.ToString();
        await ReportAsync(sink, AgentRunEventType.HookStarted, $"Hook '{hook.Name}' started ({actionType} '{hook.Action.Target}').",
            new { hookName = hook.Name, scope, triggerEventType = triggerType, actionType, target = hook.Action.Target });

        var started = Stopwatch.GetTimestamp();
        try
        {
            await _executor.ExecuteAsync(hook.Action, context, @event, cancellationToken);
            await ReportEndAsync(AgentRunEventType.HookCompleted, HookOutcomeCompleted, null);
        }
        catch (OperationCanceledException)
        {
            await ReportEndAsync(
                AgentRunEventType.HookFailed,
                HookOutcomeCancelled,
                "The hook did not finish: the run was cancelled or the hook time limit passed.");
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Hook {HookName} ({ActionType}) failed for event {EventType} and was skipped: {Reason}",
                hook.Name,
                hook.Action.Type,
                @event.Type,
                ex.Message);
            await ReportEndAsync(AgentRunEventType.HookFailed, HookOutcomeFailed, SafeErrorSummary(hook.Action.Type, ex));
        }

        Task ReportEndAsync(AgentRunEventType type, string outcome, string? error)
        {
            var durationMs = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            LariDiagnostics.RecordHookExecution(outcome, actionType);
            var message = error is null
                ? $"Hook '{hook.Name}' completed in {durationMs} ms."
                : $"Hook '{hook.Name}' {(outcome == HookOutcomeCancelled ? "did not finish" : "failed")}: {error}";
            object data = error is null
                ? new { hookName = hook.Name, scope, triggerEventType = triggerType, actionType, target = hook.Action.Target, durationMs, outcome }
                : new { hookName = hook.Name, scope, triggerEventType = triggerType, actionType, target = hook.Action.Target, durationMs, outcome, error };
            return ReportAsync(sink, type, message, data).AsTask();
        }
    }

    private async ValueTask ReportAsync(IHookRunEventSink? sink, AgentRunEventType type, string message, object data)
    {
        if (sink is null)
        {
            return;
        }

        try
        {
            // Reported even when the run was cancelled meanwhile: a started hook always gets its end event. The sink is bounded
            // and never throws; this guard only covers a sink that breaks that contract.
            await sink.PublishAsync(type, message, data, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "A hook run event ({EventType}) could not be published.", type);
        }
    }

    /// <summary>
    /// What a failed hook shows on the run's stream. A tool hook shows the tool error, redacted and clipped. A command hook shows
    /// only the first sentence of the failure (its exit code or time limit): the command's own error output may carry data.
    /// </summary>
    private static string SafeErrorSummary(HookActionType actionType, Exception exception)
    {
        var message = exception.Message;
        if (actionType != HookActionType.ExecuteTool)
        {
            var end = message.IndexOf(". ", StringComparison.Ordinal);
            if (end >= 0)
            {
                message = message[..(end + 1)];
            }
        }

        var (text, _) = SensitiveText.RedactAndCap(message.ReplaceLineEndings(" "), MaxErrorSummaryLength);
        return text.Length == 0 ? exception.GetType().Name : text;
    }

    private bool EvaluateCondition(AgentHookDefinition hook, AgentRunEvent @event)
    {
        if (string.IsNullOrWhiteSpace(hook.Condition))
        {
            return true;
        }

        var parsed = GetParsed(hook.Condition);
        if (parsed.Condition is null)
        {
            _logger.LogWarning(
                "Hook {HookName} skipped: its condition is invalid. {Error}", hook.Name, parsed.Error);
            return false;
        }

        return parsed.Condition.Evaluate(@event);
    }

    private ParsedCondition GetParsed(string condition)
    {
        if (_conditions.TryGetValue(condition, out var cached))
        {
            return cached;
        }

        var parsed = HookConditionEvaluator.TryParse(condition, out var result, out var error)
            ? new ParsedCondition(result, null)
            : new ParsedCondition(null, error);

        // Bounded: past the limit the condition is parsed again on each use instead of growing the cache.
        if (_conditions.Count < MaxCachedConditions)
        {
            _conditions.TryAdd(condition, parsed);
        }

        return parsed;
    }

    private sealed record ParsedCondition(HookCondition? Condition, string? Error);
}

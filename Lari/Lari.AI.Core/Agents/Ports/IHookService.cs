using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;

namespace Lari.AI.Core.Agents.Ports;

/// <summary>Runs a single hook action.</summary>
public interface IHookExecutor
{
    /// <summary>Runs <paramref name="action"/> for <paramref name="event"/> in the context of the run.</summary>
    Task ExecuteAsync(HookAction action, AgentExecutionContext context, AgentRunEvent @event, CancellationToken cancellationToken = default);

    /// <summary>
    /// The same, for a hook that has a time limit of its own. The caller enforces <paramref name="timeLimit"/> through
    /// <paramref name="cancellationToken"/>; an executor with a shorter default of its own must not cut the hook before it.
    /// </summary>
    Task ExecuteAsync(HookAction action, AgentExecutionContext context, AgentRunEvent @event, TimeSpan timeLimit, CancellationToken cancellationToken = default)
        => ExecuteAsync(action, context, @event, cancellationToken);
}

/// <summary>
/// Where a hook service reports the life of each hook it runs as run events (<see cref="AgentRunEventType.HookStarted"/>,
/// <see cref="AgentRunEventType.HookCompleted"/>, <see cref="AgentRunEventType.HookFailed"/>). The implementation numbers, stamps and
/// publishes the event on the run's stream without running hooks for it, and never throws: reporting must not change a run.
/// </summary>
public interface IHookRunEventSink
{
    /// <summary>
    /// Publishes a hook lifecycle event of the given <paramref name="type"/> with a message and a payload on the run stream.
    /// </summary>
    ValueTask PublishAsync(AgentRunEventType type, string message, object data, CancellationToken cancellationToken = default);
}

/// <summary>Finds and runs the hooks that match a run event.</summary>
public interface IHookService
{
    /// <summary>Runs the hooks registered for the event's type.</summary>
    Task ProcessEventAsync(AgentExecutionContext context, AgentRunEvent @event, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs the hooks of <paramref name="event"/> and reports each hook's start and end to <paramref name="sink"/>. A service that
    /// does not report ignores the sink.
    /// </summary>
    Task ProcessEventAsync(AgentExecutionContext context, AgentRunEvent @event, IHookRunEventSink? sink, CancellationToken cancellationToken = default)
        => ProcessEventAsync(context, @event, cancellationToken);

    /// <summary>Registers a hook that applies to every agent.</summary>
    void RegisterGlobalHook(AgentHookDefinition hook);
}

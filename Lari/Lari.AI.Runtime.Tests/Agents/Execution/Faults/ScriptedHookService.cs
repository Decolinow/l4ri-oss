using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Runs.Domain;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Faults;

/// <summary>A hook service whose handling of one event type misbehaves on demand: it throws, or never returns.</summary>
internal sealed class ScriptedHookService : IHookService
{
    private readonly AgentRunEventType _eventType;
    private readonly Func<CancellationToken, Task> _behaviour;

    private ScriptedHookService(AgentRunEventType eventType, Func<CancellationToken, Task> behaviour)
    {
        _eventType = eventType;
        _behaviour = behaviour;
    }

    /// <summary>Throws <see cref="InvalidOperationException"/> when it handles <paramref name="eventType"/>.</summary>
    public static ScriptedHookService ThrowingOn(AgentRunEventType eventType)
        => new(eventType, _ => throw new InvalidOperationException("hook failed"));

    /// <summary>Waits for the token when it handles <paramref name="eventType"/>, so it ends only when cancelled.</summary>
    public static ScriptedHookService HangingOn(AgentRunEventType eventType)
        => new(eventType, token => Task.Delay(Timeout.Infinite, token));

    public Task ProcessEventAsync(AgentExecutionContext context, AgentRunEvent @event, CancellationToken cancellationToken = default)
        => @event.Type == _eventType ? _behaviour(cancellationToken) : Task.CompletedTask;

    public void RegisterGlobalHook(AgentHookDefinition hook)
    {
    }
}

using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Tools.Domain;

namespace Lari.AI.Core.Tools.Ports;

/// <summary>What a <see cref="IBeforeToolHook"/> decides about a tool call.</summary>
public enum BeforeToolVerdict
{
    /// <summary>The call goes on to the next hook and then to the usual checks.</summary>
    Allow,

    /// <summary>The call is not run; the reason is returned to the model as the result of the call.</summary>
    Deny,

    /// <summary>The call waits for the approval of a person, as a tool that always needs approval does.</summary>
    RequireApproval,
}

/// <summary>The decision of a <see cref="IBeforeToolHook"/>.</summary>
/// <param name="Verdict">What to do with the call.</param>
/// <param name="Reason">Why. Shown to the model for <see cref="BeforeToolVerdict.Deny"/> and to the reviewer for <see cref="BeforeToolVerdict.RequireApproval"/>.</param>
public sealed record BeforeToolHookDecision(BeforeToolVerdict Verdict, string? Reason = null)
{
    /// <summary>Lets the call go on.</summary>
    public static BeforeToolHookDecision Allow { get; } = new(BeforeToolVerdict.Allow);

    /// <summary>Refuses the call with a reason the model reads.</summary>
    public static BeforeToolHookDecision Deny(string reason) => new(BeforeToolVerdict.Deny, reason);

    /// <summary>Sends the call to a person for approval.</summary>
    public static BeforeToolHookDecision RequireApproval(string reason) => new(BeforeToolVerdict.RequireApproval, reason);
}

/// <summary>What a <see cref="IBeforeToolHook"/> is asked about.</summary>
/// <param name="Tool">The descriptor of the tool.</param>
/// <param name="Invocation">The call: tool name, arguments as JSON, run, tenant, user and session.</param>
/// <param name="Agent">The agent that makes the call; <c>null</c> for a call that belongs to no agent.</param>
/// <param name="Origin">Where the call comes from (the model loop, a hook, a background action, the CLI bridge).</param>
public sealed record BeforeToolHookContext(
    ToolDescriptor Tool,
    ToolInvocationContext Invocation,
    AgentDefinition? Agent,
    string Origin);

/// <summary>
/// Decides, before a tool call runs, whether it may run, must be refused or must be approved by a person, for a rule such as "before
/// <c>send_email</c>, check the recipient's domain". A hook sees the call and answers; it cannot change the arguments.
/// </summary>
/// <remarks>
/// <para>
/// The tool-call pipeline asks every registered hook whose <see cref="AppliesTo"/> is true after the schema check, the authorization and
/// the preflights, and before the approval stage, in registration order. The first <see cref="BeforeToolVerdict.Deny"/> ends the
/// question; a <see cref="BeforeToolVerdict.RequireApproval"/> from any hook sends the call to approval. When an approved call resumes
/// the hooks are asked again, because the state may have changed while the call waited.
/// </para>
/// <para>
/// Each hook has its own time limit (<see cref="Timeout"/>, else the host default). A hook that throws or does not answer in time
/// counts as the failure verdict the host set (deny, by default), so a broken guard never lets a call through by accident. Cancellation
/// is passed on. A hook must be fast and read-only; slow observation work belongs to the queued hooks of an agent, which never wait.
/// </para>
/// <para>Register implementations in dependency injection as <see cref="IBeforeToolHook"/>; any number may be registered.</para>
/// </remarks>
public interface IBeforeToolHook
{
    /// <summary>The name of the hook, used in logs and in the reason of a failure.</summary>
    string Name { get; }

    /// <summary>The time this hook may take to answer; <c>null</c> uses the host default.</summary>
    TimeSpan? Timeout => null;

    /// <summary>Whether this hook is asked about calls of <paramref name="tool"/>.</summary>
    bool AppliesTo(ToolDescriptor tool);

    /// <summary>Answers for one call.</summary>
    ValueTask<BeforeToolHookDecision> EvaluateAsync(BeforeToolHookContext context, CancellationToken cancellationToken = default);
}

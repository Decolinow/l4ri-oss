using Lari.AI.Core.Tools.Domain;

namespace Lari.AI.Core.Tools.Ports;

/// <summary>
/// Checks the arguments of a tool call against the state of the system before anyone is asked to approve the call, so a call that
/// cannot succeed (an unknown campaign id, a deleted record) is refused at once and a reviewer is never asked to approve it.
/// </summary>
/// <remarks>
/// <para>
/// The tool-call pipeline runs every registered preflight whose <see cref="AppliesTo"/> is true, after the schema check and the
/// authorization (so a caller who may not use the tool learns nothing about the data) and before the approval stage. A refusal
/// reaches the model as a failed call with the preflight's code and message, and the run is not paused. The check runs again when an
/// approved call resumes, because the state may have changed while the call waited.
/// </para>
/// <para>
/// A preflight must be read-only, fast and idempotent. It adds no behaviour by itself: with none registered the pipeline is
/// unchanged. A preflight that throws refuses the call as <c>preflight_failed</c> (fail closed), so a reviewer is not asked to approve a
/// call nobody could check; cancellation is passed on.
/// </para>
/// <para>Register implementations in dependency injection as <see cref="IToolPreflight"/>; any number may be registered.</para>
/// </remarks>
public interface IToolPreflight
{
    /// <summary>Whether this preflight checks calls of <paramref name="tool"/>.</summary>
    bool AppliesTo(ToolDescriptor tool);

    /// <summary>Checks the call. Return <see cref="ToolPreflightResult.Valid"/>, or <see cref="ToolPreflightResult.Reject"/> with a stable code.</summary>
    ValueTask<ToolPreflightResult> CheckAsync(
        ToolDescriptor tool,
        ToolInvocationContext context,
        CancellationToken cancellationToken = default);
}

using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;

namespace Lari.AI.Core.Agents.Ports;

/// <summary>
/// What a <see cref="IDelegationInputFormatter"/> is told about one delegation: identifiers and names of the parent run
/// and the target agent, plus the task text the parent's model wrote. It deliberately carries no secret, credential,
/// setting, chat history or user identity.
/// </summary>
/// <param name="TenantId">Tenant of the parent run.</param>
/// <param name="ParentRunId">The run that delegates.</param>
/// <param name="RootRunId">The root of the delegation tree (the parent itself when it is the root).</param>
/// <param name="ParentAgentId">The delegating agent.</param>
/// <param name="TargetAgentId">The agent that will run the child.</param>
/// <param name="TargetAgentName">Name of the target agent.</param>
/// <param name="TargetOwnerModule">The target's <see cref="AgentDefinition.OwnerModule"/>, or null for an agent no module owns.</param>
/// <param name="ChildDepth">Delegation depth of the child run (1 for a delegation from a top-level run).</param>
/// <param name="Task">The task text of the delegation call.</param>
public sealed record DelegationInputRequest(
    string TenantId,
    AgentRunId ParentRunId,
    AgentRunId RootRunId,
    AgentId ParentAgentId,
    AgentId TargetAgentId,
    string TargetAgentName,
    string? TargetOwnerModule,
    int ChildDepth,
    string Task);

/// <summary>
/// Extension point that lets a host shape the input text of a delegated child run, per target agent or module, without
/// changing the runtime. Register one implementation in the service collection; with none registered the task text is
/// passed unchanged. The runtime calls it once per delegation, after the depth and cycle checks and before the child run
/// is created.
/// </summary>
/// <remarks>
/// A formatter that throws, or that returns null or white space, fails that delegation with the stable error
/// <see cref="DelegationInputErrors.Message"/> (event code <see cref="DelegationInputErrors.Code"/>); the child is not
/// created and the parent run continues. The exception text is logged and never shown to the model. A formatter must be
/// safe to call concurrently and should not perform slow or side-effecting work.
/// </remarks>
public interface IDelegationInputFormatter
{
    /// <summary>Returns the text the child run receives as its input.</summary>
    ValueTask<string> FormatAsync(DelegationInputRequest request, CancellationToken cancellationToken = default);
}

/// <summary>The stable error of a delegation whose input formatter failed.</summary>
public static class DelegationInputErrors
{
    /// <summary>Value of the <c>errorCode</c> field on the <c>DelegationCompleted</c> event.</summary>
    public const string Code = "delegation_input_failed";

    /// <summary>The result the parent's model receives for the delegation call.</summary>
    public const string Message = "Delegation input could not be prepared.";
}

/// <summary>Passes the task text through unchanged. This is the behavior when no formatter is registered.</summary>
public sealed class IdentityDelegationInputFormatter : IDelegationInputFormatter
{
    /// <summary>The shared instance.</summary>
    public static IdentityDelegationInputFormatter Instance { get; } = new();

    /// <inheritdoc />
    public ValueTask<string> FormatAsync(DelegationInputRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ValueTask.FromResult(request.Task);
    }
}

/// <summary>
/// Chooses a formatter by the target agent's owner module. A target whose module has no entry (or that has no module)
/// keeps its task unchanged. Module names are matched without regard to case.
/// </summary>
public sealed class ModuleDelegationInputFormatter : IDelegationInputFormatter
{
    private readonly Dictionary<string, IDelegationInputFormatter> _byModule = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Uses <paramref name="formatter"/> for targets owned by <paramref name="ownerModule"/>; a later call for the same module replaces it.</summary>
    public ModuleDelegationInputFormatter Add(string ownerModule, IDelegationInputFormatter formatter)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerModule);
        ArgumentNullException.ThrowIfNull(formatter);
        _byModule[ownerModule.Trim()] = formatter;
        return this;
    }

    /// <summary>Uses a delegate that returns the child input for targets owned by <paramref name="ownerModule"/>.</summary>
    public ModuleDelegationInputFormatter Add(string ownerModule, Func<DelegationInputRequest, string> format)
    {
        ArgumentNullException.ThrowIfNull(format);
        return Add(ownerModule, new DelegateFormatter(format));
    }

    /// <inheritdoc />
    public ValueTask<string> FormatAsync(DelegationInputRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return !string.IsNullOrWhiteSpace(request.TargetOwnerModule)
            && _byModule.TryGetValue(request.TargetOwnerModule.Trim(), out var formatter)
                ? formatter.FormatAsync(request, cancellationToken)
                : ValueTask.FromResult(request.Task);
    }

    private sealed class DelegateFormatter(Func<DelegationInputRequest, string> format) : IDelegationInputFormatter
    {
        public ValueTask<string> FormatAsync(DelegationInputRequest request, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(format(request));
    }
}

using Lari.AI.Core.Agents.Domain;

namespace Lari.AI.Runtime.Agents.Execution;

/// <summary>
/// A host-provided agent backend. Implementations must perform their own
/// capability, policy and budget preflight before invoking external processes.
/// </summary>
public interface IAgentExecutionBackend
{
    /// <summary>
    /// The execution kind the backend serves (see <see cref="Lari.AI.Core.Agents.Domain.AgentExecutionKinds"/>).
    /// </summary>
    string ExecutionKind { get; }

    /// <summary>Executes the attempt and streams the response text.</summary>
    IAsyncEnumerable<string> ExecuteAsync(AgentExecutionContext context, CancellationToken cancellationToken);
}

/// <summary>
/// What a backend can promise about a budget cap on the route it would use. A route that cannot contain
/// its own spend can only be admitted against an estimate and settled afterwards.
/// </summary>
/// <param name="Required">The host policy refuses uncontained routes while a hard limit applies.</param>
/// <param name="Provided">The route has a provider-side limit or a qualified gateway that stops spend at the cap.</param>
/// <param name="CapFromBudget">The route derives its per-attempt cap from the remaining budget, so the runtime supplies the headroom.</param>
public readonly record struct BudgetContainment(bool Required, bool Provided, bool CapFromBudget = false);

/// <summary>
/// The limits of the route's profile the runtime needs to hold an attempt's allowance: the profile's own token and USD caps (0 when none; the held
/// allowance is the smaller of the cap and the budget headroom) and how long an attempt may run (its hold lives that long plus two minutes).
/// </summary>
public readonly record struct AttemptAllowanceLimits(long MaxTokens, decimal MaxUsd, TimeSpan Timeout);

/// <summary>Optional capability of an <see cref="IAgentExecutionBackend"/>; checked before admission.</summary>
public interface IBudgetContainmentProbe
{
    /// <summary>Describes what the backend can promise about a budget cap for the attempt's route.</summary>
    BudgetContainment Assess(AgentExecutionContext context);

    /// <summary>The profile limits applied to the attempt's allowance hold; the default says there are none.</summary>
    AttemptAllowanceLimits AllowanceLimits(AgentExecutionContext context) => default;
}

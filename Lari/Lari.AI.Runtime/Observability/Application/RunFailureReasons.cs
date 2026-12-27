using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Shared.Errors;

namespace Lari.AI.Runtime.Observability.Application;

/// <summary>
/// The closed vocabulary of the <c>reason</c> label of <c>lari.agent.run_failures</c>, built from the failure classification the run
/// loop already has (the state the run ended in, the event type, the stable reason code it publishes, the error category of an
/// exception). Nothing from a message, a tool or a provider ever reaches the label. <see cref="CancelledBySystem"/> is the one reason that
/// does not come from a failed run: the orchestrators count it for a run the system cancelled (<c>RunCancellationOrigin</c>), never for one
/// a person cancelled.
/// </summary>
public static class RunFailureReasons
{
    /// <summary>No usable provider is configured for the run.</summary>
    public const string ProviderNotConfigured = "provider_not_configured";
    /// <summary>A budget was used up.</summary>
    public const string BudgetExceeded = "budget_exceeded";
    /// <summary>The provider returned an error.</summary>
    public const string ProviderError = "provider_error";
    /// <summary>A tool failed.</summary>
    public const string ToolError = "tool_error";
    /// <summary>A time limit was reached.</summary>
    public const string Timeout = "timeout";
    /// <summary>The system cancelled the run.</summary>
    public const string CancelledBySystem = "cancelled_by_system";
    /// <summary>Any other reason.</summary>
    public const string Other = "other";

    /// <summary>Every reason, which is the complete set of values of the label.</summary>
    public static readonly IReadOnlyList<string> All =
        [ProviderNotConfigured, BudgetExceeded, ProviderError, ToolError, Timeout, CancelledBySystem, Other];

    /// <summary>The reason of an exception that ended a run, by its error category.</summary>
    public static string FromException(Exception exception) => exception switch
    {
        Lari.AI.Core.Modules.Domain.ModuleNotConfiguredException => ProviderNotConfigured,
        LariException { Category: LariErrorCategory.BudgetExceeded } => BudgetExceeded,
        LariException { Category: LariErrorCategory.ModelUnavailable or LariErrorCategory.RateLimited or LariErrorCategory.ProviderError or LariErrorCategory.ProviderQuotaExceeded or LariErrorCategory.ContentFiltered } => ProviderError,
        LariException { Category: LariErrorCategory.ToolFailed or LariErrorCategory.McpUnavailable } => ToolError,
        LariException { Category: LariErrorCategory.ToolTimedOut } => Timeout,
        _ => Other,
    };

    /// <summary>
    /// The reason of a run that ended in <paramref name="finalState"/>, or null when it did not fail (completed, or cancelled by its caller).
    /// <paramref name="explicitReason"/> wins when the caller knows the cause (an exception); otherwise the event type and the stable
    /// <c>reason</c> code of the published data decide.
    /// </summary>
    public static string? Classify(AgentRunState finalState, AgentRunEventType eventType, string? explicitReason, object? data)
    {
        if (finalState is not (AgentRunState.Failed or AgentRunState.TimedOut))
        {
            return null;
        }

        if (finalState == AgentRunState.TimedOut)
        {
            return Timeout;
        }

        if (explicitReason is not null && All.Contains(explicitReason))
        {
            return explicitReason;
        }

        if (eventType == AgentRunEventType.BudgetExceeded)
        {
            return BudgetExceeded;
        }

        return ReasonCodeOf(data) switch
        {
            "provider_not_configured" => ProviderNotConfigured,
            "timed_out" => Timeout,
            "empty_model_response" or "output_limit_reached" => ProviderError,
            _ => Other,
        };
    }

    /// <summary>The structured cause of a failed run for which no exception is at hand: the stable reason code of its event data.</summary>
    internal static AgentRunError ErrorOf(object? data)
        => ReasonCodeOf(data) is { Length: > 0 } reason
            ? new AgentRunError(reason, Retryable: reason == "empty_model_response")
            : new AgentRunError(nameof(LariErrorCategory.InternalError), Retryable: false);

    private static string? ReasonCodeOf(object? data)
        => data?.GetType().GetProperty("reason")?.GetValue(data) as string;
}

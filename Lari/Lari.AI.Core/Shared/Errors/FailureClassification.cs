using Lari.AI.Core.Modules.Domain;

namespace Lari.AI.Core.Shared.Errors;

/// <summary>How a failure that ended an operation should be reported in the log.</summary>
public enum FailureLogKind
{
    /// <summary>A defect or an unknown fault: an Error with the exception and its stack trace.</summary>
    Unexpected,

    /// <summary>The provider, the model or the caller's own request refused or failed it (rate limit, quota, a 4xx, a stalled stream): a Warning without the stack.</summary>
    Operational,

    /// <summary>A module that is off or not configured for the tenant: a Warning without the stack (a configuration gap, not a defect).</summary>
    ModuleRefusal,

    /// <summary>The work was stopped (an <see cref="OperationCanceledException"/>). Without the caller's token it cannot be told from a timeout, so a dispatcher logs it as a Warning without a stack.</summary>
    Cancelled,
}

/// <summary>
/// One answer to "is this failure an expected outcome?" for the places that log the end of a run or a background dispatch, so the
/// same exception gets the same level everywhere. It only decides the log level: run state, events, metrics and audit are unchanged.
/// </summary>
public static class FailureClassification
{
    /// <summary>
    /// Returns how a failure with this exception should be logged: cancellations, module refusals and operational failures are warnings without a stack, anything else is an error.
    /// </summary>
    public static FailureLogKind Classify(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception switch
        {
            OperationCanceledException => FailureLogKind.Cancelled,
            ModuleNotEnabledException or ModuleNotConfiguredException => FailureLogKind.ModuleRefusal,
            _ when IsOperational(exception) => FailureLogKind.Operational,
            _ => FailureLogKind.Unexpected,
        };
    }

    /// <summary>
    /// A failure that comes from the provider, the model or the caller's own request rather than from a defect in the host: a
    /// <see cref="LariException"/> of any category but <see cref="LariErrorCategory.InternalError"/> and a stalled stream.
    /// </summary>
    public static bool IsOperational(Exception exception)
        => exception is TimeoutException or LariException { Category: not LariErrorCategory.InternalError };
}

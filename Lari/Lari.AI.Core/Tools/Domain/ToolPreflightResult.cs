namespace Lari.AI.Core.Tools.Domain;

/// <summary>
/// The verdict of an <see cref="Ports.IToolPreflight"/> on a tool call: the arguments may go on to approval and execution, or the
/// call is refused with a stable code and a message the model can act on.
/// </summary>
public sealed record ToolPreflightResult
{
    private ToolPreflightResult(bool isValid, string? errorCode, string? message)
    {
        IsValid = isValid;
        ErrorCode = errorCode;
        Message = message;
    }

    /// <summary>True when the call may go on.</summary>
    public bool IsValid { get; }

    /// <summary>A stable, machine-readable code for a refusal (for example <c>campaign_not_found</c>); <c>null</c> when the call is valid.</summary>
    public string? ErrorCode { get; }

    /// <summary>What the model reads for a refusal: short, safe to show, and saying what to change; <c>null</c> when the call is valid.</summary>
    public string? Message { get; }

    /// <summary>The call is valid as far as this check can tell.</summary>
    public static ToolPreflightResult Valid { get; } = new(true, null, null);

    /// <summary>Refuses the call. A blank <paramref name="errorCode"/> becomes <see cref="ToolErrorCodes.InvalidArguments"/>.</summary>
    public static ToolPreflightResult Reject(string errorCode, string message)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        return new ToolPreflightResult(
            false,
            string.IsNullOrWhiteSpace(errorCode) ? ToolErrorCodes.InvalidArguments : errorCode.Trim(),
            message.Trim());
    }
}

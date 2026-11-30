namespace Lari.AI.Core.Tools.Domain;

/// <summary>
/// Thrown by a tool to report an expected failure (a missing file, a refused path, an invalid argument). The reflection tool
/// invoker turns it into an error result: <see cref="ToolInvocationResult.IsError"/> is set, <see cref="ToolInvocationResult.ErrorCode"/>
/// carries <see cref="ErrorCode"/>, and the model reads <see cref="Exception.Message"/> as the response. The message must therefore
/// be short and safe to show: no stack trace and no host detail the model should not see. Any other exception is an unexpected
/// failure and goes through the pipeline's general failure path.
/// </summary>
public sealed class ToolExecutionException : Exception
{
    /// <summary>
    /// Creates the exception. <paramref name="errorCode"/> becomes the result error code (a blank one becomes <see cref="ToolErrorCodes.ToolError"/>); <paramref name="message"/> is what the model reads, so keep it short and safe to show. <paramref name="isRetryable"/> says whether the same call may succeed later.
    /// </summary>
    public ToolExecutionException(string errorCode, string message, bool isRetryable = false)
        : base(message)
    {
        ErrorCode = string.IsNullOrWhiteSpace(errorCode) ? ToolErrorCodes.ToolError : errorCode;
        IsRetryable = isRetryable;
    }

    /// <summary>A stable code from <see cref="ToolErrorCodes"/>.</summary>
    public string ErrorCode { get; }

    /// <summary>True when the same call may succeed later.</summary>
    public bool IsRetryable { get; }
}

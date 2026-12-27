namespace Lari.AI.Core.Shared.Errors;

/// <summary>
/// An error with a <see cref="LariErrorCategory"/>, so callers and the API can react to the kind of failure.
/// </summary>
public sealed class LariException : Exception
{
    /// <summary>The category of the failure.</summary>
    public LariErrorCategory Category { get; }

    private readonly bool? _isRetryable;

    /// <summary>
    /// True when retrying the same operation may succeed without changing the request. Unless the thrower says otherwise it
    /// is derived from <see cref="Category"/>: <see cref="LariErrorCategory.RateLimited"/> and
    /// <see cref="LariErrorCategory.ModelUnavailable"/> are retryable; every other category is not.
    /// </summary>
    public bool IsRetryable
    {
        get => _isRetryable ?? Category is LariErrorCategory.RateLimited or LariErrorCategory.ModelUnavailable;
        init => _isRetryable = value;
    }

    /// <summary>
    /// Optional delay a caller should wait before retrying, when the failing dependency reported one.
    /// Null means no delay was provided; it is advisory and only meaningful when <see cref="IsRetryable"/> is true.
    /// </summary>
    public TimeSpan? RetryAfter { get; init; }

    /// <summary>Creates the exception with a category and a message.</summary>
    public LariException(LariErrorCategory category, string message)
        : base(message)
    {
        Category = category;
    }

    /// <summary>Creates the exception with a category, a message and the exception that caused it.</summary>
    public LariException(LariErrorCategory category, string message, Exception inner)
        : base(message, inner)
    {
        Category = category;
    }
}

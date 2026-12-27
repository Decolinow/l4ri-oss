namespace Lari.AI.Core.Shared.Errors;

/// <summary>The category of a failure, stable across providers and backends.</summary>
public enum LariErrorCategory
{
    /// <summary>The request is malformed or fails validation.</summary>
    InvalidRequest,
    /// <summary>The caller is not authenticated.</summary>
    Unauthorized,
    /// <summary>A policy denied the operation.</summary>
    PolicyDenied,
    /// <summary>The model or provider cannot be reached.</summary>
    ModelUnavailable,
    /// <summary>The provider rate limit was reached.</summary>
    RateLimited,
    /// <summary>The request is longer than the model's context window.</summary>
    ContextLimitExceeded,
    /// <summary>A tool failed.</summary>
    ToolFailed,
    /// <summary>A tool call timed out.</summary>
    ToolTimedOut,
    /// <summary>An MCP server is unavailable.</summary>
    McpUnavailable,
    /// <summary>Retrieval of knowledge failed.</summary>
    RetrievalFailed,
    /// <summary>A store failed to persist or read data.</summary>
    PersistenceFailed,
    /// <summary>A budget is used up.</summary>
    BudgetExceeded,
    /// <summary>The operation was cancelled.</summary>
    Cancelled,
    /// <summary>The provider returned an error.</summary>
    ProviderError,
    /// <summary>An unexpected internal error.</summary>
    InternalError,

    /// <summary>
    /// The provider account has no quota left (monthly spend cap reached, billing problem). Not retryable:
    /// retrying fails until access resumes.
    /// </summary>
    ProviderQuotaExceeded,

    /// <summary>
    /// The provider's own content policy removed or refused the result (for example Veo or Imagen filtering a generated video or image).
    /// Not <see cref="PolicyDenied"/>, which is the framework's own policy engine. Not retryable: the same request is filtered again.
    /// </summary>
    ContentFiltered
}

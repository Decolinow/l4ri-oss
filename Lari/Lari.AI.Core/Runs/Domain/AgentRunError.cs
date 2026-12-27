using System.Text.Json.Serialization;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Shared.Errors;

namespace Lari.AI.Core.Runs.Domain;

/// <summary>Why a run failed, in a form a client can act on without reading the message.</summary>
/// <param name="Kind">
/// A stable code. For a failure that carries an error category it is the name of the <see cref="LariErrorCategory"/> member (such as
/// <c>RateLimited</c> or <c>ProviderQuotaExceeded</c>); for a stop the runtime decides itself it is the <c>reason</c> code of the event
/// data (such as <c>timed_out</c>, <c>iteration_limit</c> or <c>empty_model_response</c>); a failure with neither is
/// <c>InternalError</c>. Treat an unknown value as a failure that cannot be retried unless <see cref="Retryable"/> says otherwise.
/// </param>
/// <param name="Retryable">True when running the same request again may succeed without changing it.</param>
public sealed record AgentRunError(string Kind, bool Retryable)
{
    /// <summary>The wait the provider asked for before the call is made again (<c>retry-after</c>); <c>null</c> when it named none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TimeSpan? RetryAfter { get; init; }

    /// <summary>The cause of a run ended by <paramref name="exception"/>. Nothing from the message of the exception is copied.</summary>
    public static AgentRunError FromException(Exception exception) => exception switch
    {
        LariException failure => new(failure.Category.ToString(), failure.IsRetryable)
        {
            RetryAfter = ModelCallRetryPolicy.RetryAfterOf(failure)
        },
        ModuleNotConfiguredException => new(ModuleNotConfiguredException.ErrorCode, false),
        _ => new(nameof(LariErrorCategory.InternalError), false)
    };
}

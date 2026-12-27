using System.Net;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Shared.Errors;

namespace Lari.AI.Runtime.Runs.Application;

/// <summary>
/// Default <see cref="IContextLengthExceededDetector"/>. A <see cref="LariException"/> category decides first (the provider
/// adapters classify from the status and error code), then an HTTP 413 status, then the message text
/// (<see cref="ContextOverflowMessage"/>) for chat clients that only say it in words.
/// </summary>
public sealed class HeuristicContextLengthExceededDetector : IContextLengthExceededDetector
{
    /// <inheritdoc />
    public bool IsContextLengthExceeded(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is LariException lari)
            {
                if (lari.Category == LariErrorCategory.ContextLimitExceeded)
                {
                    return true;
                }

                // A refusal for another known reason: a shorter prompt would not change it, whatever its text says.
                if (lari.Category is LariErrorCategory.RateLimited or LariErrorCategory.ProviderQuotaExceeded
                    or LariErrorCategory.BudgetExceeded or LariErrorCategory.Unauthorized)
                {
                    return false;
                }
            }

            if (current is HttpRequestException { StatusCode: HttpStatusCode.RequestEntityTooLarge }
                || ContextOverflowMessage.Matches(current.Message))
            {
                return true;
            }
        }

        return false;
    }
}

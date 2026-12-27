using Lari.AI.Storage.Ports;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;

namespace Lari.AI.Api;

/// <summary>
/// Maps a <see cref="UserMediaQuotaExceededException"/> that a request lets escape (an upload route or a host module storing media for
/// the caller) to HTTP 413 with the code <c>user_media_quota_exceeded</c>, the limit that was hit (<c>items</c> or <c>bytes</c>), the
/// configured maximum and what the caller holds. The numbers are the caller's own, so they are safe to return.
/// </summary>
public sealed class UserMediaQuotaExceededExceptionHandler : IExceptionHandler
{
    /// <summary>The error code of the response.</summary>
    public const string Code = "user_media_quota_exceeded";

    /// <inheritdoc />
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        if (exception is not UserMediaQuotaExceededException quota)
        {
            return false;
        }

        var problem = new ProblemDetails
        {
            Status = StatusCodes.Status413PayloadTooLarge,
            Title = "Media Storage Quota Exceeded",
            Detail = quota.Message + " Delete some media or wait until it expires.",
            Extensions = { ["code"] = Code, ["limit"] = quota.Limit, ["max"] = quota.Max, ["current"] = quota.Current },
        };
        httpContext.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
        Lari.AI.Extensions.Web.Localization.PortugueseErrorCatalog.LocalizeFor(httpContext, problem);
        await httpContext.Response.WriteAsJsonAsync(problem, cancellationToken);
        return true;
    }
}

using Lari.AI.Core.Identity.Ports;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;

namespace Lari.AI.Api;

/// <summary>
/// Strict access cache (<c>Lari:Access:Cache:Strict</c>): an access change that the cache could not take is refused before it is written, with
/// <c>503 access_cache_unavailable</c>, because applying it would leave other replicas free to serve the old access.
/// </summary>
public sealed class AccessCacheUnavailableExceptionHandler : IExceptionHandler
{
    /// <summary>
    /// Writes a <c>503</c> problem document for an <see cref="AccessCacheUnavailableException"/> and returns true; returns false for any other exception so the next handler runs. The body carries the extension <c>code</c> = <c>access_cache_unavailable</c> and a fixed message.
    /// </summary>
    /// <param name="httpContext">The failing request.</param>
    /// <param name="exception">The exception that escaped the request.</param>
    /// <param name="cancellationToken">Aborts writing the response.</param>
    /// <returns>True when the exception was handled and the response written.</returns>
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        if (exception is not AccessCacheUnavailableException)
        {
            return false;
        }

        var problem = new ProblemDetails
        {
            Status = StatusCodes.Status503ServiceUnavailable,
            Title = "Access cache unavailable",
            Detail = "The change was not written because the access cache could not take the invalidation. Try again shortly.",
            Extensions = { ["code"] = "access_cache_unavailable" }
        };
        httpContext.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        Lari.AI.Extensions.Web.Localization.PortugueseErrorCatalog.LocalizeFor(httpContext, problem);
        await httpContext.Response.WriteAsJsonAsync(problem, cancellationToken);
        return true;
    }
}

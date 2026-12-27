using Lari.AI.Core.Modules.Domain;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;

namespace Lari.AI.Api;

/// <summary>
/// Maps <see cref="ModuleNotConfiguredException"/> (a provider is enabled but a required setting is empty) to HTTP 409 with a
/// problem document that names the module and the missing parameters, never their values. The request is valid; the
/// installation has to be completed first, so it is a conflict with the server's state, not a client or server fault.
/// </summary>
public sealed class ModuleNotConfiguredExceptionHandler : IExceptionHandler
{
    /// <summary>
    /// Writes a <c>409</c> problem document for a <see cref="ModuleNotConfiguredException"/> and returns true; returns false for any other exception so the next handler runs. The body carries the exception message, <c>code</c>, <c>moduleName</c> and <c>missingParameters</c> (names only).
    /// </summary>
    /// <param name="httpContext">The failing request.</param>
    /// <param name="exception">The exception that escaped the request.</param>
    /// <param name="cancellationToken">Aborts writing the response.</param>
    /// <returns>True when the exception was handled and the response written.</returns>
    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken)
    {
        if (exception is not ModuleNotConfiguredException ex)
        {
            return false;
        }

        var problem = new ProblemDetails
        {
            Status = StatusCodes.Status409Conflict,
            Title = "Provider Not Configured",
            Detail = ex.Message,
            Extensions =
            {
                ["code"] = ModuleNotConfiguredException.ErrorCode,
                ["moduleName"] = ex.ModuleName,
                ["missingParameters"] = ex.MissingParameters,
            },
        };

        httpContext.Response.StatusCode = StatusCodes.Status409Conflict;
        Lari.AI.Extensions.Web.Localization.PortugueseErrorCatalog.LocalizeFor(httpContext, problem);
        await httpContext.Response.WriteAsJsonAsync(problem, cancellationToken);
        return true;
    }
}

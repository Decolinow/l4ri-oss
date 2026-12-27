using Lari.AI.Core.Modules.Domain;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;

namespace Lari.AI.Api;

/// <summary>Maps a <see cref="ModuleNotEnabledException"/> (the module a request needs is switched off for the install) to HTTP 403 with a problem document that names the module.</summary>
public sealed class ModuleNotEnabledExceptionHandler : IExceptionHandler
{
    /// <summary>
    /// Writes a <c>403</c> problem document for a <see cref="ModuleNotEnabledException"/> and returns true; returns false for any other exception so the next handler runs. The body carries the exception message and <c>moduleName</c>.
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
        if (exception is not ModuleNotEnabledException ex)
        {
            return false;
        }

        var problem = new ProblemDetails
        {
            Status = StatusCodes.Status403Forbidden,
            Title = "Module Not Enabled",
            Detail = ex.Message,
            Extensions = { ["moduleName"] = ex.ModuleName }
        };

        httpContext.Response.StatusCode = StatusCodes.Status403Forbidden;
        Lari.AI.Extensions.Web.Localization.PortugueseErrorCatalog.LocalizeFor(httpContext, problem);
        await httpContext.Response.WriteAsJsonAsync(problem, cancellationToken);
        return true;
    }
}

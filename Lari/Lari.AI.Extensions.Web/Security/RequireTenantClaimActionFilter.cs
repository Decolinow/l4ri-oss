using Lari.AI.Core.Identity.Domain;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using System.Security.Claims;

namespace Lari.AI.Api.Security;

/// <summary>
/// Answers <c>401</c> when the authenticated principal carries no tenant claim, so an administrative controller never falls back to a
/// shared or default tenant (and never fails with a <c>500</c> for lack of one). Apply it with <c>[TypeFilter(typeof(RequireTenantClaimActionFilter))]</c>.
/// </summary>
public sealed class RequireTenantClaimActionFilter : IAsyncActionFilter
{
    /// <summary>Short-circuits with an empty <c>401</c> result when the tenant claim is missing or blank; otherwise runs the action.</summary>
    public Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (string.IsNullOrWhiteSpace(context.HttpContext.User.FindFirstValue(LariClaimTypes.TenantId)))
        {
            context.Result = new UnauthorizedResult();
            return Task.CompletedTask;
        }

        return next();
    }
}

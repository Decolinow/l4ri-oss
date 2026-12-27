using Lari.AI.Core.Identity.Domain;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using System.Security.Claims;

namespace Lari.AI.Api.Security;

/// <summary>
/// Refuses a request that was authenticated by a personal access token (<c>403</c>). Apply it to what must be done in a signed-in session:
/// changing a password or a second factor, and creating tokens, so that a leaked token cannot make itself permanent or take over the account.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class DenyPersonalTokenAttribute : Attribute, IAsyncAuthorizationFilter
{
    /// <inheritdoc />
    public Task OnAuthorizationAsync(AuthorizationFilterContext context)
    {
        if (context.HttpContext.User.FindFirstValue(LariClaimTypes.AuthMethod) == LariClaimTypes.AuthMethodPersonalToken)
        {
            context.Result = new ObjectResult(new { message = "This action needs a signed-in session; a personal access token cannot do it." }) { StatusCode = StatusCodes.Status403Forbidden };
        }

        return Task.CompletedTask;
    }
}

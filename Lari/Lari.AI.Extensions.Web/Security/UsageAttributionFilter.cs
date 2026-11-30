using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Identity.Domain;
using Microsoft.AspNetCore.Mvc.Filters;
using System.Security.Claims;

namespace Lari.AI.Api.Security;

/// <summary>
/// Opens the <see cref="ModelCallUsageScope"/> of an authenticated API request (tenant and user of the caller), so the embeddings
/// and supporting model calls a request causes (RAG upload, import, retry and search, memory writes and searches, description
/// suggestions) are written to the usage ledger with the caller as their user. Services that know more (the agent of a tool
/// call, the collection of a search) open nested scopes that keep this user. An anonymous request opens nothing.
/// </summary>
public sealed class UsageAttributionFilter : IAsyncActionFilter
{
    /// <summary>
    /// Runs the action inside a <see cref="ModelCallUsageScope"/> for the caller when the request is authenticated and carries both a
    /// user id and a tenant claim; otherwise runs the action without a scope. The scope ends when the action completes.
    /// </summary>
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var user = context.HttpContext.User;
        var userId = user.FindFirstValue(ClaimTypes.NameIdentifier);
        var tenantId = user.FindFirstValue(LariClaimTypes.TenantId);
        // No tenant claim, no attribution: usage is never booked to a default tenant.
        if (user.Identity?.IsAuthenticated != true || string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(tenantId))
        {
            await next();
            return;
        }

        using var scope = ModelCallUsageScope.Begin(new ModelCallAttribution(tenantId, userId));
        await next();
    }
}

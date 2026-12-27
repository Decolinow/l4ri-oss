using Lari.AI.Api.Security;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Extensions.Web;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// The Alexa settings belong to who can act through Alexa (use tools) or sets the channel up. A person who only reads and chats is refused.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
internal sealed class RequireAlexaAccessAttribute : Attribute, IAuthorizationFilter
{
    public void OnAuthorization(AuthorizationFilterContext context)
    {
        var user = context.HttpContext.User;
        if (user.Identity?.IsAuthenticated == true
            && !LariAuthorization.Has(user, LariPermissions.ToolsExecute)
            && !LariAuthorization.Has(user, LariPermissions.ChannelsManage))
        {
            context.Result = new ForbidResult();
        }
    }
}

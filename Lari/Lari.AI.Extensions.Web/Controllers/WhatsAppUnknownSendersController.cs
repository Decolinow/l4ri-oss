using System.Security.Claims;
using Lari.AI.Api.Security;
using Lari.AI.Core.ChannelSettings;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Extensions.Web;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// <c>GET api/admin/channels/whatsapp/unknown-senders</c> (<c>lari.channels.manage</c>): how many messages from numbers without a
/// link the tenant's WhatsApp ignored. Answers 404 when nothing keeps the count.
/// </summary>
[ApiController]
[Authorize(Policy = LariPermissions.ChannelsManage)]
[RequireTenantClaim]
[Route("api/admin/channels/whatsapp/unknown-senders")]
public sealed class WhatsAppUnknownSendersController(IChannelUnknownSenderCounter? counter = null) : ControllerBase
{
    /// <summary>The count and the time of the latest ignored message.</summary>
    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken cancellationToken)
        => counter is null
            ? NotFound()
            : Ok(await counter.GetAsync(User.FindFirstValue(LariClaimTypes.TenantId) ?? string.Empty, "whatsapp", cancellationToken));
}

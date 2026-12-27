using Lari.AI.Storage.Ports;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// The anonymous half of the short access: <c>GET api/lari/media/{mediaId}/shared?token=...</c> serves the bytes to an element that cannot
/// send an <c>Authorization</c> header. The token comes from <c>POST api/lari/media/{mediaId}/access</c>; it names the tenant, owner, media
/// and disposition and ends after a few minutes. It is not strictly single-use (a video element sends several <c>Range</c> requests to one
/// URL), and every request re-checks the record, so media that expired or was deleted stops answering at once. Any bad, foreign or
/// expired token answers 404.
/// </summary>
[ApiController]
[AllowAnonymous]
[Route("api/lari/media")]
public sealed class UserMediaSharedController : ControllerBase
{
    private readonly IUserMediaStore? _store;
    private readonly IUserMediaTokenProtector? _tokens;
    private readonly TimeProvider _time;

    /// <summary>Builds the controller.</summary>
    /// <param name="store">The media store; <c>null</c> when the host did not register it.</param>
    /// <param name="tokens">Opens the access tokens; <c>null</c> when the host cannot issue them.</param>
    /// <param name="time">The clock used for the token deadline; defaults to <see cref="TimeProvider.System"/>.</param>
    public UserMediaSharedController(IUserMediaStore? store = null, IUserMediaTokenProtector? tokens = null, TimeProvider? time = null)
    {
        _store = store;
        _tokens = tokens;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Serves the media a valid token opens (<c>Range</c> supported, same headers as the authenticated route).</summary>
    [HttpGet("{mediaId}/shared")]
    public async Task<IActionResult> Shared(string mediaId, [FromQuery] string? token, CancellationToken cancellationToken)
    {
        if (_store is null || _tokens is null || string.IsNullOrEmpty(token))
        {
            return UserMediaDelivery.NotFound();
        }

        var payload = _tokens.Unprotect(token);
        if (payload is null
            || !string.Equals(payload.MediaId, mediaId, StringComparison.Ordinal)
            || payload.ExpiresAt <= _time.GetUtcNow())
        {
            return UserMediaDelivery.NotFound();
        }

        return await UserMediaDelivery.ServeAsync(
            _store, Request, payload.TenantId, payload.OwnerUserId, mediaId, payload.Disposition, cancellationToken);
    }
}

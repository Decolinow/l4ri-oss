using System.Security.Claims;
using Lari.AI.Api.Security;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.PersonalTokens;
using Lari.AI.Runtime.Identity.PersonalTokens;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Lari.AI.Api.Controllers;

/// <summary>Body of <c>POST api/me/tokens</c>.</summary>
/// <param name="Name">A label, 1 to 80 characters.</param>
/// <param name="Permissions">The permissions the token gets; each must be held by the caller.</param>
/// <param name="ExpiresInDays">Lifetime in days; the default is 30 and the most is 365.</param>
public sealed record CreatePersonalTokenRequest(string? Name, IReadOnlyList<string>? Permissions, double? ExpiresInDays = null);

/// <summary>A personal access token as the API shows it: never the value and never the hash.</summary>
public sealed record PersonalTokenView(
    Guid Id, string UserId, string Name, string TokenPrefix, IReadOnlyList<string> Permissions,
    DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, DateTimeOffset? LastUsedAt, DateTimeOffset? RevokedAt, string? RevokedBy, bool Active)
{
    internal static PersonalTokenView From(PersonalAccessToken token, DateTimeOffset now) => new(
        token.Id, token.UserId, token.Name, token.TokenPrefix, token.Permissions, token.CreatedAt, token.ExpiresAt,
        token.LastUsedAt, token.RevokedAt, token.RevokedBy, token.IsActive(now));
}

/// <summary>The answer to a created token: the view and the value, which is shown this once.</summary>
public sealed record PersonalTokenCreatedView(PersonalTokenView Token, string Value);

/// <summary>
/// The personal access tokens of the signed-in user: create, list and revoke. A token is created in a session, never with another token
/// (<see cref="DenyPersonalTokenAttribute"/>), carries only permissions the caller holds, and its value is returned once, in the response
/// to the create call, with <c>Cache-Control: no-store</c>.
/// </summary>
[ApiController]
[Authorize]
[RequireTenantClaim]
[DenyPersonalToken]
[Route("api/me/tokens")]
public sealed class PersonalAccessTokensController : ControllerBase
{
    private readonly PersonalAccessTokenService _tokens;

    /// <summary>Creates the controller.</summary>
    public PersonalAccessTokensController(PersonalAccessTokenService tokens) => _tokens = tokens;

    /// <summary>
    /// <c>POST api/me/tokens</c>. Creates a token for the caller. Returns 201 with <c>{ token, value }</c>, or 400 <c>{ message }</c> when the name,
    /// the permissions (empty, or one the caller does not hold) or the lifetime are not acceptable, or the caller already has the most active tokens.
    /// </summary>
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreatePersonalTokenRequest request, CancellationToken cancellationToken)
    {
        TimeSpan? lifetime = request.ExpiresInDays is { } days ? TimeSpan.FromDays(days) : null;
        var result = await _tokens.CreateAsync(TenantId, UserId, request.Name, request.Permissions, lifetime, cancellationToken);
        if (result.Created is not { } created)
        {
            return BadRequest(new { message = result.Error });
        }

        Response.Headers.CacheControl = "no-store";
        return Created($"api/me/tokens/{created.Token.Id}", new PersonalTokenCreatedView(PersonalTokenView.From(created.Token, DateTimeOffset.UtcNow), created.Value));
    }

    /// <summary><c>GET api/me/tokens</c>. The caller's tokens, newest first, without values.</summary>
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        return Ok((await _tokens.ListAsync(TenantId, UserId, cancellationToken)).Select(token => PersonalTokenView.From(token, now)));
    }

    /// <summary><c>DELETE api/me/tokens/{id}</c>. Revokes one of the caller's tokens. Returns 204, or 404 when it does not exist or is already revoked.</summary>
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Revoke(Guid id, CancellationToken cancellationToken)
        => await _tokens.RevokeAsync(TenantId, id, UserId, mayRevokeOthers: false, cancellationToken) switch
        {
            PersonalAccessTokenRevokeResult.Revoked => NoContent(),
            _ => NotFound()
        };

    private string TenantId => User.FindFirstValue(LariClaimTypes.TenantId) ?? throw new InvalidOperationException("The tenant claim is missing.");

    private string UserId => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
}

/// <summary>
/// An administrator's view of the personal access tokens of the tenant: who has which token, and revocation of any of them (for example
/// when a person leaves). Needs <c>lari.profiles.manage</c>.
/// </summary>
[ApiController]
[Authorize(Policy = LariPermissions.ProfilesManage)]
[RequireTenantClaim]
[Route("api/admin/personal-tokens")]
public sealed class PersonalAccessTokensAdminController : ControllerBase
{
    private readonly PersonalAccessTokenService _tokens;

    /// <summary>Creates the controller.</summary>
    public PersonalAccessTokensAdminController(PersonalAccessTokenService tokens) => _tokens = tokens;

    /// <summary><c>GET api/admin/personal-tokens</c>. Every token of the tenant, newest first, without values.</summary>
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        return Ok((await _tokens.ListAllAsync(TenantId, cancellationToken)).Select(token => PersonalTokenView.From(token, now)));
    }

    /// <summary><c>DELETE api/admin/personal-tokens/{id}</c>. Revokes any token of the tenant. Returns 204, or 404.</summary>
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Revoke(Guid id, CancellationToken cancellationToken)
        => await _tokens.RevokeAsync(TenantId, id, User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty, mayRevokeOthers: true, cancellationToken) switch
        {
            PersonalAccessTokenRevokeResult.Revoked => NoContent(),
            _ => NotFound()
        };

    private string TenantId => User.FindFirstValue(LariClaimTypes.TenantId) ?? throw new InvalidOperationException("The tenant claim is missing.");
}

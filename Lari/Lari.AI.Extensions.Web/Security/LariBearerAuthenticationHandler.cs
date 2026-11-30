using Lari.AI.Core.Identity.Ports;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using System.Security.Claims;
using System.Text.Encodings.Web;

using Lari.AI.Core.Identity.Domain;

namespace Lari.AI.Api.Security;

/// <summary>
/// Authentication handler for the <c>LariBearer</c> scheme. It reads an opaque access token, resolves it through
/// <see cref="ILariAuthenticationService"/> and, when the token maps to an access profile, builds a
/// <see cref="ClaimsPrincipal"/> with name identifier, name, email, tenant id, roles, permissions and access profile ids as claims.
/// A request without a token yields no result (anonymous); an unknown or expired token fails authentication.
/// </summary>
public sealed class LariBearerAuthenticationHandler
    : AuthenticationHandler<AuthenticationSchemeOptions>
{
    /// <summary>Authentication scheme name (<c>LariBearer</c>) of this handler.</summary>
    public const string SchemeName = "LariBearer";
    private readonly ILariAuthenticationService _authenticationService;

    /// <summary>Creates the handler.</summary>
    /// <param name="options">Scheme options monitor (the scheme has no options of its own).</param>
    /// <param name="logger">Logger factory used by the base handler.</param>
    /// <param name="encoder">URL encoder used by the base handler.</param>
    /// <param name="authenticationService">Resolves an access token to the caller's effective access profile.</param>
    public LariBearerAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        ILariAuthenticationService authenticationService)
        : base(options, logger, encoder)
    {
        _authenticationService = authenticationService;
    }

    /// <summary>
    /// Takes the token from the <c>Authorization: Bearer</c> header (or, only for paths under <c>/hubs/lari/runs</c>, from the
    /// <c>access_token</c> query parameter used by WebSocket clients) and resolves it to a principal.
    /// </summary>
    /// <returns>No result without a token, a failure for an invalid or expired token, otherwise a successful ticket.</returns>
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var token = GetAccessToken();
        if (string.IsNullOrWhiteSpace(token))
        {
            return AuthenticateResult.NoResult();
        }

        var profile = await _authenticationService.GetAccessProfileAsync(
            token,
            Context.RequestAborted);
        if (profile is null)
        {
            return AuthenticateResult.Fail("The access token is invalid or expired.");
        }

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, profile.UserId),
            new(ClaimTypes.Name, profile.DisplayName),
            new(ClaimTypes.Email, profile.Email),
            new(LariClaimTypes.TenantId, profile.TenantId)
        };
        claims.AddRange(profile.Roles.Select(role => new Claim(ClaimTypes.Role, role)));
        claims.AddRange(profile.Permissions.Select(permission =>
            new Claim(LariClaimTypes.Permission, permission)));
        // One claim per access profile the user holds (built-in and custom ids): AgentAccessPolicy matches RequiredProfiles against it.
        claims.AddRange(profile.ProfileIds.Select(profileId =>
            new Claim(LariClaimTypes.Profile, profileId)));

        var identity = new ClaimsIdentity(claims, SchemeName);
        var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName);
        return AuthenticateResult.Success(ticket);
    }

    private string? GetAccessToken()
    {
        const string bearerPrefix = "Bearer ";
        var authorization = Request.Headers.Authorization.ToString();
        if (authorization.StartsWith(bearerPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return authorization[bearerPrefix.Length..].Trim();
        }

        if (Request.Path.StartsWithSegments("/hubs/lari/runs")
            && Request.Query.TryGetValue("access_token", out var queryToken))
        {
            return queryToken.ToString();
        }

        return null;
    }
}

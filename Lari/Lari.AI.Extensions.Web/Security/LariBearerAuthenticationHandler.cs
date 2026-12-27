using Lari.AI.Api.Controllers;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Runtime.Identity.PersonalTokens;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Configuration;
using Lari.AI.Runtime.Identity.Authentication;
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
    /// <summary>
    /// Configuration key that says whether a session or personal token is still accepted in the <c>access_token</c> query parameter of the
    /// hubs (default <see langword="true"/>, for clients that do not ask for a hub ticket yet).
    /// </summary>
    public const string AllowQueryTokenKey = "Lari:Authentication:AllowHubAccessTokenQuery";

    /// <summary>Authentication scheme name (<c>LariBearer</c>) of this handler.</summary>
    public const string SchemeName = "LariBearer";
    private readonly ILariAuthenticationService _authenticationService;
    private readonly PersonalAccessTokenService? _personalTokens;
    private readonly IExternalSignInCodeStore? _codes;
    private readonly IEffectiveAccessResolver? _accessResolver;
    private readonly IConfiguration? _configuration;
    private readonly IAuthenticationSessionStore? _sessions;

    /// <summary>Creates the handler.</summary>
    /// <param name="options">Scheme options monitor (the scheme has no options of its own).</param>
    /// <param name="logger">Logger factory used by the base handler.</param>
    /// <param name="encoder">URL encoder used by the base handler.</param>
    /// <param name="authenticationService">Resolves an access token to the caller's effective access profile.</param>
    /// <param name="personalTokens">Optional personal access token service; without it personal tokens are not accepted.</param>
    /// <param name="codes">Optional single-use code store; without it (or without a resolver) hub tickets are not accepted.</param>
    /// <param name="accessResolver">Optional resolver of the access of the user a hub ticket was issued to.</param>
    /// <param name="configuration">Optional configuration, read for <see cref="AllowQueryTokenKey"/>.</param>
    /// <param name="sessions">Optional session store, told which client uses each session so a person can tell their devices apart.</param>
    public LariBearerAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        ILariAuthenticationService authenticationService,
        PersonalAccessTokenService? personalTokens = null,
        IExternalSignInCodeStore? codes = null,
        IEffectiveAccessResolver? accessResolver = null,
        IConfiguration? configuration = null,
        IAuthenticationSessionStore? sessions = null)
        : base(options, logger, encoder)
    {
        _authenticationService = authenticationService;
        _personalTokens = personalTokens;
        _codes = codes;
        _accessResolver = accessResolver;
        _configuration = configuration;
        _sessions = sessions;
    }

    /// <summary>
    /// Takes the token from the <c>Authorization: Bearer</c> header (or, only for the hubs, under <c>/hubs/lari</c>, from the
    /// <c>access_token</c> query parameter used by WebSocket clients) and resolves it to a principal. In the query it is normally a
    /// single-use hub ticket (<c>POST api/auth/hub-ticket</c>), which is consumed here.
    /// </summary>
    /// <returns>No result without a token, a failure for an invalid or expired token, otherwise a successful ticket.</returns>
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var token = GetAccessToken(out var fromQuery);
        if (string.IsNullOrWhiteSpace(token))
        {
            return AuthenticateResult.NoResult();
        }

        if (fromQuery && token.StartsWith(HubTickets.Prefix, StringComparison.Ordinal))
        {
            return await RedeemHubTicketAsync(token);
        }

        if (fromQuery && !QueryTokenAllowed())
        {
            return AuthenticateResult.Fail("Connect to the hub with a hub ticket.");
        }

        Guid? personalTokenId = null;
        UserAccessProfile? profile;
        if (_personalTokens is not null && PersonalAccessTokenService.LooksLikeToken(token))
        {
            // A personal access token acts with the permissions it was created with (and the owner still holds), and with no role.
            var principal = await _personalTokens.AuthenticateAsync(token, Context.RequestAborted);
            profile = principal?.Profile;
            personalTokenId = principal?.TokenId;
        }
        else
        {
            profile = await _authenticationService.GetAccessProfileAsync(
                token,
                Context.RequestAborted);
        }

        if (profile is null)
        {
            return AuthenticateResult.Fail("The access token is invalid or expired.");
        }

        if (_sessions is not null && personalTokenId is null)
        {
            await SessionClients.SeenAsync(_sessions, PasswordAuthenticationService.HashToken(token), Context);
        }

        return Success(
            profile.UserId, profile.DisplayName, profile.Email, profile.TenantId,
            profile.Roles, profile.Permissions, profile.ProfileIds, personalTokenId,
            mfaEnrollmentRequired: personalTokenId is null && profile is { MfaRequired: true, MfaEnabled: false });
    }

    private async Task<AuthenticateResult> RedeemHubTicketAsync(string ticket)
    {
        if (_codes is not null && _accessResolver is not null
            && await _codes.RedeemAsync(HubTickets.StoreKey(ticket), Context.RequestAborted) is { } code
            && code.ExpiresAt > DateTimeOffset.UtcNow
            // Resolved now, so a user deactivated after the ticket was issued gets nothing.
            && await _accessResolver.ResolveAsync(code.TenantId, code.UserId, Context.RequestAborted) is { } access)
        {
            return Success(
                access.UserId, access.DisplayName, access.Email, access.TenantId,
                access.Roles, access.Permissions, access.ProfileIds, personalTokenId: null,
                // The ticket route is closed to a session that still has to enroll, so none was issued to one.
                mfaEnrollmentRequired: false);
        }

        return AuthenticateResult.Fail("The hub ticket is invalid, expired or already used.");
    }

    private bool QueryTokenAllowed()
        => !bool.TryParse(_configuration?[AllowQueryTokenKey], out var allowed) || allowed;

    private static AuthenticateResult Success(
        string userId,
        string displayName,
        string email,
        string tenantId,
        IEnumerable<string> roles,
        IEnumerable<string> permissions,
        IEnumerable<string> profileIds,
        Guid? personalTokenId,
        bool mfaEnrollmentRequired)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, userId),
            new(ClaimTypes.Name, displayName),
            new(ClaimTypes.Email, email),
            new(LariClaimTypes.TenantId, tenantId)
        };
        claims.AddRange(roles.Select(role => new Claim(ClaimTypes.Role, role)));
        claims.AddRange(permissions.Select(permission =>
            new Claim(LariClaimTypes.Permission, permission)));
        // One claim per access profile the user holds (built-in and custom ids): AgentAccessPolicy matches RequiredProfiles against it.
        claims.AddRange(profileIds.Select(profileId =>
            new Claim(LariClaimTypes.Profile, profileId)));

        if (personalTokenId is { } tokenId)
        {
            claims.Add(new Claim(LariClaimTypes.AuthMethod, LariClaimTypes.AuthMethodPersonalToken));
            claims.Add(new Claim(LariClaimTypes.TokenId, tokenId.ToString()));
        }
        else if (mfaEnrollmentRequired)
        {
            claims.Add(new Claim(LariClaimTypes.MfaEnrollmentRequired, "true"));
        }

        var identity = new ClaimsIdentity(claims, SchemeName);
        var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName);
        return AuthenticateResult.Success(ticket);
    }

    private string? GetAccessToken(out bool fromQuery)
    {
        fromQuery = false;
        const string bearerPrefix = "Bearer ";
        var authorization = Request.Headers.Authorization.ToString();
        if (authorization.StartsWith(bearerPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return authorization[bearerPrefix.Length..].Trim();
        }

        if (Request.Path.StartsWithSegments("/hubs/lari")
            && Request.Query.TryGetValue("access_token", out var queryToken))
        {
            fromQuery = true;
            return queryToken.ToString();
        }

        return null;
    }
}

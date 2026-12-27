using Lari.AI.Api.Security;
using Lari.AI.Core.Identity.Authentication;
using Lari.AI.Core.Identity.Configuration;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Extensions.Web;
using Lari.AI.Runtime.Identity.Authentication;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using System.Security.Claims;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// Browser-based social sign-in (Google, GitHub) under <c>api/auth/external</c>. All actions are anonymous. The flow is
/// <c>GET {provider}</c> (challenge) then the provider callback then <c>GET complete/{provider}</c>, which redirects to the frontend
/// with a one-time code that the frontend redeems with <c>POST exchange</c> for a normal session. Tenant resolution: in
/// single-tenant mode the first tenant is always used; otherwise the requested tenant id (trimmed, lower-cased, <c>default</c> when blank).
/// The tenant must exist and be active, and the provider must be enabled in the tenant's system settings.
/// </summary>
[ApiController]
[AllowAnonymous]
[Route("api/auth/external")]
public sealed class ExternalAuthController : ControllerBase
{
    private readonly ILariAuthenticationService _authentication;
    private readonly ISystemSettingsStore _settings;
    private readonly IExternalSignInCodeStore _codes;
    private readonly ITenantStore _tenants;
    private readonly IGlobalSystemSettingsStore _globalSettings;
    private readonly IConfiguration _configuration;

    /// <summary>Creates the controller.</summary>
    /// <param name="authentication">Resolves or provisions the account for the external identity and issues sessions.</param>
    /// <param name="settings">Per-tenant system settings (provider enablement, self-registration, default profiles, presentation).</param>
    /// <param name="codes">Store of the single-use external sign-in codes.</param>
    /// <param name="configuration">Configuration, used for <c>Frontend:BaseUrl</c> (default <c>http://localhost:3000</c>).</param>
    /// <param name="tenants">Tenant store; an in-memory store is used when <see langword="null"/>.</param>
    /// <param name="globalSettings">Global system settings (tenant mode, first tenant); in-memory defaults are used when <see langword="null"/>.</param>
    public ExternalAuthController(
        ILariAuthenticationService authentication,
        ISystemSettingsStore settings,
        IExternalSignInCodeStore codes,
        IConfiguration configuration,
        ITenantStore? tenants = null,
        IGlobalSystemSettingsStore? globalSettings = null)
    {
        _authentication = authentication;
        _settings = settings;
        _codes = codes;
        _tenants = tenants ?? new InMemoryTenantStore();
        _globalSettings = globalSettings ?? new InMemoryGlobalSystemSettingsStore();
        _configuration = configuration;
    }

    /// <summary>
    /// <c>GET api/auth/external/{provider}</c>. Anonymous. Starts the OAuth challenge for <c>google</c> or <c>github</c> (case-insensitive)
    /// and answers a redirect to the provider; the tenant id is carried through the challenge so <see cref="Complete"/> can use it.
    /// </summary>
    /// <param name="provider">Provider name, <c>google</c> or <c>github</c>.</param>
    /// <param name="tenantId">Optional tenant id (query string); ignored in single-tenant mode, where a different id is refused.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// A challenge redirect to the provider. <c>404</c> <c>{ message }</c> for an unknown or unconfigured provider;
    /// <c>401</c> <c>{ message }</c> for an unknown, inactive or (in single-tenant mode) mismatching tenant;
    /// <c>403</c> <c>{ message }</c> when the provider is disabled in the tenant's settings.
    /// </returns>
    [HttpGet("{provider}")]
    public async Task<IActionResult> Start(
        string provider,
        [FromQuery] string? tenantId = null,
        CancellationToken cancellationToken = default)
    {
        var scheme = GetScheme(provider);
        if (scheme is null
            || !LariExternalAuthentication.IsConfigured(_configuration, scheme))
        {
            return NotFound(new { message = "External provider not configured." });
        }

        var globalSettings = await _globalSettings.GetAsync(cancellationToken);
        var normalizedTenant = ResolveTenantId(globalSettings, tenantId);
        if (!await IsTenantValidAsync(
                globalSettings,
                normalizedTenant,
                tenantId,
                cancellationToken))
        {
            return Unauthorized(new { message = "Invalid or inactive tenant." });
        }

        var settings = await _settings.GetAsync(
            normalizedTenant,
            cancellationToken);
        if (!IsEnabled(settings, scheme))
        {
            return StatusCode(
                StatusCodes.Status403Forbidden,
                new { message = "This authentication provider is disabled." });
        }

        var callback = Url.ActionLink(
            nameof(Complete),
            values: new { provider = scheme })
            ?? throw new InvalidOperationException("Could not create the OAuth callback.");
        var properties = new AuthenticationProperties
        {
            RedirectUri = callback
        };
        properties.Items["tenantId"] = normalizedTenant;
        return Challenge(properties, scheme);
    }

    /// <summary>
    /// <c>GET api/auth/external/complete/{provider}</c>. Anonymous. Callback target of the OAuth challenge: validates the external cookie,
    /// the tenant and the provider enablement, requires a subject and a verified email from the provider, resolves or creates the
    /// account (self-registration and default profiles come from the tenant settings), stores a single-use code that expires after
    /// 2 minutes, signs out the external cookie and redirects to the frontend with <c>oauthCode</c> and <c>provider</c> in the URL fragment.
    /// </summary>
    /// <param name="provider">Provider name, <c>google</c> or <c>github</c>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// Always a redirect to <c>Frontend:BaseUrl</c>: with <c>oauthCode</c> on success, or with an <c>oauthError</c> message when the identity
    /// could not be validated, the tenant is invalid or inactive, the provider is disabled, no verified email came back, or no
    /// linked account exists and registration is disabled.
    /// </returns>
    [HttpGet("complete/{provider}")]
    public async Task<IActionResult> Complete(
        string provider,
        CancellationToken cancellationToken)
    {
        var scheme = GetScheme(provider);
        var external = await HttpContext.AuthenticateAsync(
            LariExternalAuthentication.ExternalCookieScheme);
        if (scheme is null || !external.Succeeded || external.Principal is null)
        {
            return RedirectWithError("The external identity could not be validated.");
        }

        string? tenantIdValue = null;
        external.Properties?.Items.TryGetValue("tenantId", out tenantIdValue);
        var globalSettings = await _globalSettings.GetAsync(cancellationToken);
        var tenantId = ResolveTenantId(globalSettings, tenantIdValue);
        if (!await IsTenantValidAsync(
                globalSettings,
                tenantId,
                tenantIdValue,
                cancellationToken))
        {
            return RedirectWithError("Invalid or inactive tenant.");
        }

        var settings = await _settings.GetAsync(tenantId, cancellationToken);
        if (!IsEnabled(settings, scheme))
        {
            return RedirectWithError("This provider has been disabled.");
        }

        var subject = external.Principal.FindFirstValue(ClaimTypes.NameIdentifier);
        var email = external.Principal.FindFirstValue(ClaimTypes.Email);
        if (string.IsNullOrWhiteSpace(subject) || string.IsNullOrWhiteSpace(email))
        {
            return RedirectWithError(
                "The provider did not return a verified email.");
        }

        var profile = await _authentication.AuthenticateExternalAsync(
            new ExternalAuthenticationCommand(
                tenantId,
                scheme,
                subject,
                email,
                external.Principal.FindFirstValue(ClaimTypes.Name) ?? email,
                external.Principal.FindFirstValue("lari:external_username"),
                settings.SelfRegistrationEnabled,
                settings.DefaultProfileIds),
            cancellationToken);
        if (profile is null)
        {
            return RedirectWithError(
                "No linked account exists and new registrations are disabled.");
        }

        var rawCode = PasswordAuthenticationService.CreateOpaqueToken();
        await _codes.SetAsync(
            new ExternalSignInCode(
                PasswordAuthenticationService.ExternalSignInCodeKey(rawCode),
                tenantId,
                profile.UserId,
                DateTimeOffset.UtcNow.AddMinutes(2)),
            cancellationToken);
        await HttpContext.SignOutAsync(
            LariExternalAuthentication.ExternalCookieScheme);

        var frontendUrl = GetFrontendUrl();
        return Redirect(
            // In the fragment, which the browser never sends to a server: the code stays out of access logs and referrers.
            $"{frontendUrl}#oauthCode={Uri.EscapeDataString(rawCode)}"
            + $"&provider={Uri.EscapeDataString(scheme)}");
    }

    /// <summary>
    /// <c>POST api/auth/external/exchange</c>. Anonymous. Redeems the one-time code from the callback redirect (the code is consumed
    /// on first use) and issues a session for the user it was created for.
    /// </summary>
    /// <param name="request">Body <c>{ "code" }</c>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// <c>200</c> with the authentication result (tokens and access profile enriched with the tenant locale, currency and time zone).
    /// <c>400</c> <c>{ message }</c> for a blank code; <c>401</c> <c>{ message }</c> when the code is unknown, expired or already used,
    /// or the tenant is invalid or inactive; <c>401</c> with an empty body when no session could be issued.
    /// </returns>
    [HttpPost("exchange")]
    [EnableRateLimiting(LariRateLimitPolicyNames.AuthPolicy)]
    [RequestSizeLimit(64 * 1024)]
    public async Task<IActionResult> Exchange(
        [FromBody] ExternalCodeExchangeRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Code))
        {
            return BadRequest(new { message = "Invalid external code." });
        }

        var code = await _codes.RedeemAsync(
            PasswordAuthenticationService.ExternalSignInCodeKey(request.Code),
            cancellationToken);
        if (code is null)
        {
            return Unauthorized(new
            {
                message = "The external code has expired or has already been used."
            });
        }

        var globalSettings = await _globalSettings.GetAsync(cancellationToken);
        var tenantId = ResolveTenantId(globalSettings, code.TenantId);
        if (!await IsTenantValidAsync(
                globalSettings,
                tenantId,
                code.TenantId,
                cancellationToken))
        {
            return Unauthorized(new { message = "Invalid or inactive tenant." });
        }

        var result = await _authentication.IssueSessionAsync(
            tenantId,
            code.UserId,
            cancellationToken);
        return result is null
            ? Unauthorized()
            : Ok(await result.WithTenantPresentationAsync(_settings, cancellationToken));
    }

    private IActionResult RedirectWithError(string message)
        => Redirect(
            $"{GetFrontendUrl()}?oauthError={Uri.EscapeDataString(message)}");

    private string GetFrontendUrl()
        => FrontendOrigin.Resolve(_configuration);

    private static string? GetScheme(string provider)
        => provider.Trim().ToLowerInvariant() switch
        {
            "google" => LariExternalAuthentication.GoogleScheme,
            "github" => LariExternalAuthentication.GitHubScheme,
            _ => null
        };

    private static bool IsEnabled(
        LariSystemSettings settings,
        string provider)
        => provider switch
        {
            LariExternalAuthentication.GoogleScheme =>
                settings.GoogleAuthenticationEnabled,
            LariExternalAuthentication.GitHubScheme =>
                settings.GitHubAuthenticationEnabled,
            _ => false
        };

    private static string ResolveTenantId(
        GlobalSystemSettings settings,
        string? requestedTenantId)
        => settings.TenantMode == TenantMode.SingleTenant
            ? settings.FirstTenantId
            : NormalizeTenant(requestedTenantId);

    private async ValueTask<bool> IsTenantValidAsync(
        GlobalSystemSettings globalSettings,
        string tenantId,
        string? requestedTenantId,
        CancellationToken cancellationToken)
    {
        if (globalSettings.TenantMode == TenantMode.SingleTenant
            && !string.IsNullOrWhiteSpace(requestedTenantId)
            && !requestedTenantId.Equals(
                globalSettings.FirstTenantId,
                StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var tenant = await _tenants.GetAsync(tenantId, cancellationToken);
        return tenant is not null && tenant.Status == TenantStatus.Active;
    }

    private static string NormalizeTenant(string? tenantId)
        => string.IsNullOrWhiteSpace(tenantId)
            ? "default"
            : tenantId.Trim().ToLowerInvariant();
}

/// <summary>Request body of <c>POST api/auth/external/exchange</c>.</summary>
/// <param name="Code">The raw one-time code received as <c>oauthCode</c> in the fragment of the frontend redirect.</param>
public sealed record ExternalCodeExchangeRequest(string Code);

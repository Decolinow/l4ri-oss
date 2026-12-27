using Lari.AI.Api.Security;
using Lari.AI.Core.Identity.Authentication;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Configuration;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Extensions.Web;
using Lari.AI.Extensions.Web.OAuthServer;
using Lari.AI.Runtime.Identity.Application;
using Lari.AI.Runtime.Identity.Authentication;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Lari.AI.Extensions.Web.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using System.Globalization;
using System.Security.Claims;
using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using System.Text.Json.Serialization;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// Sign-in, registration, session and account endpoints under <c>api/auth</c>. The host's fallback policy requires an authenticated
/// caller, so every action without <c>[AllowAnonymous]</c> needs a valid bearer token. Anonymous actions resolve the tenant like this:
/// in single-tenant mode the first tenant is always used (a different requested id is refused with <c>401</c>); otherwise the requested
/// id is trimmed and lower-cased (<c>default</c> when blank). The tenant must exist and be active, else <c>401</c> <c>{ message }</c>.
/// Bootstrap, self-registration, sign-in, MFA verification and disabling, and password change are rate limited by <see cref="LariRateLimitPolicyNames.AuthPolicy"/> (<c>429</c>).
/// </summary>
[ApiController]
[DenyPersonalToken]
[Route("api/auth")]
public sealed class AuthController : ControllerBase
{
    private readonly ILariAuthenticationService _authenticationService;
    private readonly IUserAccessStore _users;
    private readonly ISystemSettingsStore _settings;
    private readonly ITenantStore _tenants;
    private readonly IGlobalSystemSettingsStore _globalSettings;
    private readonly ITenantMembershipStore _memberships;
    private readonly ISecurityAuditStore _audit;
    private static readonly TimeSpan SelfServiceResetLifetime = TimeSpan.FromMinutes(30);
    private readonly IPasswordResetNotifier? _passwordResetNotifier;
    private readonly ILogger<AuthController> _logger;
    private readonly IConfiguration _configuration;
    private readonly IUserPreferencesStore? _preferences;
    private readonly AccessProfileService _access;
    private readonly IPermissionCatalog? _catalog;

    private const int AuthBodyLimitBytes = 64 * 1024;
    private readonly IAuthenticationSessionStore? _sessions;
    private readonly IHumanChallengeVerifier? _humanChallenge;
    private readonly int _idleTimeoutMinutes;

    /// <summary>Creates the controller.</summary>
    /// <param name="authenticationService">Registration, password and MFA sign-in, sessions, roles and MFA enrollment.</param>
    /// <param name="users">Store of the tenant's user accounts and access profiles.</param>
    /// <param name="settings">Per-tenant system settings (registration switches, default profiles, presentation).</param>
    /// <param name="configuration">Configuration; read for <c>Authentication:TenantBootstrapAllowlist</c>, <c>Authentication:BootstrapRestrictedPermissions</c>, <c>Authentication:SelfRegistrationByDefault</c> (bootstrap) and the external provider credentials.</param>
    /// <param name="tenants">Tenant store; an in-memory store when <see langword="null"/>.</param>
    /// <param name="globalSettings">Global system settings (tenant mode, first tenant); in-memory defaults when <see langword="null"/>.</param>
    /// <param name="memberships">Tenant membership store; an in-memory store when <see langword="null"/>.</param>
    /// <param name="audit">Security audit store (tenant switches); an in-memory store when <see langword="null"/>.</param>
    /// <param name="preferences">User preferences store; when <see langword="null"/> the preferences routes answer <c>501</c>.</param>
    /// <param name="access">Access profile service; built from the memberships, users, settings and audit stores when <see langword="null"/>.</param>
    /// <param name="passwordResetNotifier">Delivers self-service reset tokens; when <see langword="null"/> <c>password/forgot</c> answers <c>404</c>.</param>
    /// <param name="logger">Records a reset message that could not be sent.</param>
    /// <param name="sessions">Session store; lets a change of the second factor keep only the caller's session.</param>
    /// <param name="humanChallenge">Asked after repeated failed sign-ins; <see langword="null"/> when no provider is configured.</param>
    /// <param name="authenticationOptions">The session rules the status route tells the client.</param>
    /// <param name="catalog">Permission catalogue that names a missing permission; its id is shown when <see langword="null"/>.</param>
    public AuthController(
        ILariAuthenticationService authenticationService,
        IUserAccessStore users,
        ISystemSettingsStore settings,
        IConfiguration configuration,
        ITenantStore? tenants = null,
        IGlobalSystemSettingsStore? globalSettings = null,
        ITenantMembershipStore? memberships = null,
        ISecurityAuditStore? audit = null,
        IUserPreferencesStore? preferences = null,
        AccessProfileService? access = null,
        IPasswordResetNotifier? passwordResetNotifier = null,
        ILogger<AuthController>? logger = null,
        IAuthenticationSessionStore? sessions = null,
        IHumanChallengeVerifier? humanChallenge = null,
        Microsoft.Extensions.Options.IOptions<LariAuthenticationOptions>? authenticationOptions = null,
        IPermissionCatalog? catalog = null)
    {
        _catalog = catalog;
        _sessions = sessions;
        _humanChallenge = humanChallenge;
        _idleTimeoutMinutes = (authenticationOptions?.Value ?? new LariAuthenticationOptions()).IdleTimeoutMinutes;
        _passwordResetNotifier = passwordResetNotifier;
        _logger = logger ?? NullLogger<AuthController>.Instance;
        _authenticationService = authenticationService;
        _users = users;
        _settings = settings;
        _tenants = tenants ?? new InMemoryTenantStore();
        _globalSettings = globalSettings ?? new InMemoryGlobalSystemSettingsStore();
        _memberships = memberships ?? new InMemoryTenantMembershipStore();
        _audit = audit ?? new InMemorySecurityAuditStore();
        _configuration = configuration;
        _preferences = preferences;
        _access = access ?? new AccessProfileService(
            memberships: _memberships,
            users: _users,
            settings: _settings,
            audit: _audit);
    }

    /// <summary>
    /// <c>GET api/auth/status</c>. Anonymous. Tells a sign-in page what to offer for the tenant.
    /// </summary>
    /// <param name="tenantId">Optional tenant id (query string); ignored in single-tenant mode.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// <c>200</c> with <c>requiresBootstrap</c> (the tenant has no user yet), <c>tenantMode</c>, <c>tenantId</c>, <c>registrationEnabled</c>,
    /// <c>passwordRegistrationEnabled</c>, <c>googleAuthenticationEnabled</c> / <c>gitHubAuthenticationEnabled</c> (enabled in settings and
    /// configured on the host), <c>googleConfigured</c>, <c>gitHubConfigured</c>, <c>passwordRecoveryEnabled</c> (the host can send reset tokens),
    /// <c>bootstrapCodeRequired</c>, <c>sessionIdleTimeoutMinutes</c> (0 when there is no idle limit), and the tenant's <c>locale</c>, <c>currency</c> and <c>timeZone</c>.
    /// Registration flags are <c>false</c> while bootstrap is required. The tenant is not validated here.
    /// </returns>
    [AllowAnonymous]
    [HttpGet("status")]
    public async Task<IActionResult> Status(
        [FromQuery] string? tenantId = null,
        CancellationToken cancellationToken = default)
    {
        var globalSettings = await _globalSettings.GetAsync(cancellationToken);
        var effectiveTenantId = ResolveTenantId(globalSettings, tenantId);
        var requiresBootstrap =
            !await _authenticationService.HasRegisteredUsersAsync(
                effectiveTenantId,
                cancellationToken);
        var settings = await _settings.GetAsync(
            effectiveTenantId,
            cancellationToken);
        var googleConfigured =
            LariExternalAuthentication.IsConfigured(_configuration, "Google");
        var gitHubConfigured =
            LariExternalAuthentication.IsConfigured(_configuration, "GitHub");
        return Ok(new
        {
            requiresBootstrap,
            tenantMode = globalSettings.TenantMode.ToString(),
            tenantId = effectiveTenantId,
            registrationEnabled =
                !requiresBootstrap && settings.SelfRegistrationEnabled,
            passwordRegistrationEnabled =
                !requiresBootstrap
                && settings.SelfRegistrationEnabled
                && settings.PasswordRegistrationEnabled,
            googleAuthenticationEnabled =
                settings.GoogleAuthenticationEnabled && googleConfigured,
            gitHubAuthenticationEnabled =
                settings.GitHubAuthenticationEnabled && gitHubConfigured,
            googleConfigured,
            gitHubConfigured,
            passwordRecoveryEnabled = !requiresBootstrap && _passwordResetNotifier is not null,
            bootstrapCodeRequired = requiresBootstrap && !string.IsNullOrWhiteSpace(_configuration["Authentication:BootstrapToken"]),
            sessionIdleTimeoutMinutes = _idleTimeoutMinutes,
            locale = settings.Presentation.Locale,
            currency = settings.Presentation.Currency,
            timeZone = settings.Presentation.TimeZone
        });
    }

    /// <summary>
    /// <c>POST api/auth/bootstrap</c>. Anonymous. Registers the first administrator of a tenant: the user gets the built-in Administrator
    /// profile plus the host-level <c>lari.tenants.manage</c> and <c>lari.platform.view</c> grants (and any profile built from
    /// <c>Authentication:BootstrapRestrictedPermissions</c>). The first call also creates the tenant (and records it as the first tenant
    /// in the global settings) and writes default tenant settings. When <c>Authentication:BootstrapToken</c> is set the body must carry
    /// it as <c>bootstrapCode</c>, else <c>403</c> <c>bootstrap_code_required</c>. If <c>Authentication:TenantBootstrapAllowlist</c> (comma-separated) is set, only listed tenant ids may be bootstrapped.
    /// </summary>
    /// <param name="request">Body with tenant id, user name, email, display name and password.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// <c>201</c> with the created access profile (location is <see cref="Me"/>). <c>400</c> <c>{ message }</c> for invalid credentials;
    /// the access failure status and <c>{ message, code }</c> for invalid restricted permissions; <c>403</c> when the tenant is not in the
    /// allowlist or the first tenant is inactive; <c>409</c> when another tenant is the first tenant, the tenant already has users, or tenant creation conflicts.
    /// </returns>
    [AllowAnonymous]
    [HttpPost("bootstrap")]
    [RequestSizeLimit(AuthBodyLimitBytes)]
    [EnableRateLimiting(LariRateLimitPolicyNames.AuthPolicy)]
    public async Task<IActionResult> Bootstrap(
        [FromBody] BootstrapRequest request,
        CancellationToken cancellationToken)
    {
        var globalSettings = await _globalSettings.GetAsync(cancellationToken);
        var bootstrapTenantId = NormalizeTenant(request.TenantId);

        if (!IsTenantBootstrapAllowed(bootstrapTenantId))
        {
            return StatusCode(
                StatusCodes.Status403Forbidden,
                new { message = "Tenant bootstrap is restricted to a preconfigured allowlist and this tenant is not on it." });
        }

        if (!IsBootstrapCodeAccepted(request.BootstrapCode))
        {
            return StatusCode(
                StatusCodes.Status403Forbidden,
                new { message = "The setup code is missing or wrong.", code = "bootstrap_code_required" });
        }

        var existingTenants = await _tenants.ListAsync(
            includeDeleted: true,
            cancellationToken);
        var firstTenant = existingTenants.FirstOrDefault(tenant => tenant.IsFirst);

        if (firstTenant is null)
        {
            if (globalSettings.Version > 0
                && !bootstrapTenantId.Equals(
                    globalSettings.FirstTenantId,
                    StringComparison.OrdinalIgnoreCase))
            {
                return Conflict(new
                {
                    message = $"The first tenant is '{globalSettings.FirstTenantId}'."
                });
            }
        }
        else
        {
            if (!bootstrapTenantId.Equals(firstTenant.Id, StringComparison.OrdinalIgnoreCase))
            {
                return Conflict(new
                {
                    message = $"The first tenant is '{firstTenant.Id}'."
                });
            }

            if (firstTenant.Status != TenantStatus.Active)
            {
                return StatusCode(
                    StatusCodes.Status403Forbidden,
                    new { message = "The first tenant is not active." });
            }
        }

        if (await _authenticationService.HasRegisteredUsersAsync(
                bootstrapTenantId,
                cancellationToken))
        {
            return Conflict(new { message = "The initial administrator has already been registered for this tenant." });
        }

        var registerCommand = new RegisterUserCommand(
            bootstrapTenantId,
            request.Email,
            request.DisplayName,
            request.Password,
            [BuiltInAccessProfiles.AdministratorId],
            // The first administrator also holds the two host-level grants; everything else comes from the Administrator profile.
            [LariPermissions.TenantsManage, LariPermissions.PlatformView],
            request.UserName);

        // Reject invalid administrator credentials before any tenant or global-setting write.
        try
        {
            registerCommand.Validate();
        }
        catch (ArgumentException exception)
        {
            return BadRequest(new { message = exception.Message });
        }

        // Grant-restricted permissions the host gives to the first administrator (the only way the first holder appears). Shape-checked
        // here, before any write; the profile itself is written just before the account.
        var restrictedPermissions = ReadBootstrapRestrictedPermissions();
        if (restrictedPermissions.Count > 0 && AccessProfileService.ValidateBootstrapPermissions(restrictedPermissions) is { } invalidRestricted)
        {
            return AccessResponses.ToActionResult(invalidRestricted);
        }

        if (firstTenant is null)
        {
            try
            {
                firstTenant = await _tenants.CreateAsync(
                    new Tenant(
                        bootstrapTenantId,
                        bootstrapTenantId,
                        TenantStatus.Active,
                        IsFirst: true,
                        DateTimeOffset.UtcNow,
                        DateTimeOffset.UtcNow),
                    cancellationToken);

                if (globalSettings.Version == 0)
                {
                    await _globalSettings.UpsertAsync(
                        globalSettings with
                        {
                            FirstTenantId = firstTenant.Id,
                            UpdatedAt = DateTimeOffset.UtcNow,
                            UpdatedBy = "system"
                        },
                        expectedVersion: globalSettings.Version,
                        cancellationToken);
                }
            }
            catch (InvalidOperationException exception)
            {
                return Conflict(new { message = exception.Message });
            }
        }

        try
        {
            if (restrictedPermissions.Count > 0)
            {
                var restrictedProfile = await _access.EnsureBootstrapProfileAsync(bootstrapTenantId, restrictedPermissions, cancellationToken);
                if (!restrictedProfile.Succeeded)
                {
                    return AccessResponses.ToActionResult(restrictedProfile.Failure!);
                }

                registerCommand = registerCommand with
                {
                    ProfileIds = [BuiltInAccessProfiles.AdministratorId, restrictedProfile.Value!.Id]
                };
            }

            var profile = await _authenticationService.RegisterAsync(
                registerCommand,
                cancellationToken);
            await _settings.UpsertAsync(
                LariSystemSettings.CreateDefault(bootstrapTenantId) with
                {
                    // Closed unless the host asks for open sign-up; an administrator changes it later in the settings.
                    SelfRegistrationEnabled = bool.TryParse(_configuration["Authentication:SelfRegistrationByDefault"], out var open) && open,
                    UpdatedAt = DateTimeOffset.UtcNow,
                    UpdatedBy = profile.UserId
                },
                cancellationToken);
            return CreatedAtAction(nameof(Me), profile);
        }
        catch (ArgumentException exception)
        {
            return BadRequest(new { message = exception.Message });
        }
    }

    /// <summary>
    /// <c>POST api/auth/register</c>. Anonymous, rate limited (<see cref="LariRateLimitPolicyNames.AuthPolicy"/>). Self-registration with user name and password in an existing tenant; the user receives the
    /// tenant's default access profiles and a session is returned immediately.
    /// </summary>
    /// <param name="request">Body with tenant id, user name, email, display name and password.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// <c>200</c> with the authentication result (token, expiry and profile with the tenant presentation). <c>400</c> <c>{ message }</c> for invalid
    /// input or a taken email or user name; <c>401</c> for an invalid tenant (or when no session could be issued); <c>403</c> when self-registration or password
    /// registration is disabled in the tenant settings; <c>409</c> when the tenant has no administrator yet (bootstrap first).
    /// When the host registers an <see cref="IPasswordResetNotifier"/> the answer does not tell whether the email has an account: a
    /// new and a taken email both get <c>202</c> <c>{ signInRequired: true, message }</c> without a session.
    /// </returns>
    [AllowAnonymous]
    [HttpPost("register")]
    [RequestSizeLimit(AuthBodyLimitBytes)]
    [EnableRateLimiting(LariRateLimitPolicyNames.AuthPolicy)]
    public async Task<IActionResult> RegisterSelf(
        [FromBody] SelfRegistrationRequest request,
        CancellationToken cancellationToken)
    {
        var globalSettings = await _globalSettings.GetAsync(cancellationToken);
        var tenantId = ResolveTenantId(globalSettings, request.TenantId);
        var tenantError = await ValidateTenantAsync(
            globalSettings,
            tenantId,
            request.TenantId,
            cancellationToken);
        if (tenantError is not null)
        {
            return tenantError;
        }
        if (!await _authenticationService.HasRegisteredUsersAsync(tenantId, cancellationToken))
        {
            return Conflict(new
            {
                message = "Complete the administrator registration first."
            });
        }

        var settings = await _settings.GetAsync(tenantId, cancellationToken);
        if (!settings.SelfRegistrationEnabled
            || !settings.PasswordRegistrationEnabled)
        {
            return StatusCode(
                StatusCodes.Status403Forbidden,
                new { message = "Registration by username and password is disabled." });
        }

        // With a way to reach the owner of an address, the answer must not say whether that address has an account.
        var hideExistingEmail = _passwordResetNotifier is not null;
        // A taken user name is refused before the email is looked at, so that refusal is the same for a new and a taken email.
        if (hideExistingEmail
            && !string.IsNullOrWhiteSpace(request.UserName)
            && await _users.GetByUserNameAsync(tenantId, request.UserName.Trim().ToLowerInvariant(), cancellationToken) is not null)
        {
            return BadRequest(new { message = "This username is already in use." });
        }

        try
        {
            var profile = await _authenticationService.RegisterAsync(
                new RegisterUserCommand(
                    tenantId,
                    request.Email,
                    request.DisplayName,
                    request.Password,
                    settings.DefaultProfileIds,
                    null,
                    request.UserName),
                cancellationToken);
            if (hideExistingEmail)
            {
                return SignInRequired();
            }

            var result = await _authenticationService.IssueSessionAsync(
                tenantId,
                profile.UserId,
                cancellationToken);
            return result is null
                ? Unauthorized()
                : Ok(await result.WithTenantPresentationAsync(_settings, cancellationToken));
        }
        catch (Exception exception)
            when (exception is ArgumentException or InvalidOperationException)
        {
            if (hideExistingEmail && exception is InvalidOperationException
                && await EmailIsTakenAsync(tenantId, request.Email, cancellationToken))
            {
                return SignInRequired();
            }

            return BadRequest(new { message = exception.Message });
        }
    }

    private AcceptedResult SignInRequired()
        => Accepted((object)new
        {
            signInRequired = true,
            message = "If this email was not registered yet, the account was created. Sign in to continue."
        });

    private async Task<bool> EmailIsTakenAsync(string tenantId, string email, CancellationToken cancellationToken)
        => await _users.GetByEmailAsync(tenantId, email.Trim().ToLowerInvariant(), cancellationToken) is not null;

    /// <summary>
    /// <c>POST api/auth/login</c>. Anonymous, rate limited (<see cref="LariRateLimitPolicyNames.AuthPolicy"/>). Password sign-in with the
    /// identifier (<c>identifier</c>, else <c>userName</c>, else <c>email</c>) and password.
    /// </summary>
    /// <param name="request">Body with tenant id, one identifier and the password.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// <c>200</c> with the authentication result (token, expiry and profile with the tenant presentation), or <c>{ mfaRequired: true, mfaChallengeCode }</c>
    /// when the user has a second factor (finish with <see cref="VerifyMfa"/>). <c>401</c> <c>{ message }</c> for an invalid tenant or credentials (the message does not say which).
    /// <c>429</c> <c>{ message }</c> with <c>Retry-After</c> after too many sign-ins with the same identifier, from any address.
    /// With a human challenge configured, repeated failures answer <c>401</c> <c>{ code: "human_challenge_required", provider, siteKey }</c>
    /// instead; a request with an accepted <c>challengeToken</c> is not held back by the lockout or the identifier limit.
    /// </returns>
    [AllowAnonymous]
    [HttpPost("login")]
    [RequestSizeLimit(AuthBodyLimitBytes)]
    [EnableRateLimiting(LariRateLimitPolicyNames.AuthPolicy)]
    public async Task<IActionResult> Login(
        [FromBody] LoginRequest request,
        CancellationToken cancellationToken)
    {
        var globalSettings = await _globalSettings.GetAsync(cancellationToken);
        var tenantId = ResolveTenantId(globalSettings, request.TenantId);
        var tenantError = await ValidateTenantAsync(
            globalSettings,
            tenantId,
            request.TenantId,
            cancellationToken);
        if (tenantError is not null)
        {
            return tenantError;
        }

        var humanVerified = _humanChallenge is not null
            && !string.IsNullOrWhiteSpace(request.ChallengeToken)
            && await _humanChallenge.VerifyAsync(
                request.ChallengeToken, HttpContext?.Connection.RemoteIpAddress?.ToString(), cancellationToken);

        // A person who passed the challenge is not held back by what strangers did with the same identifier; the per-address limit stays.
        if (!humanVerified && HttpContext?.RequestServices?.GetService<LariLoginIdentifierLimiter>() is { } identifierLimiter)
        {
            using var lease = await identifierLimiter.AcquireAsync(tenantId, request.Credential, cancellationToken);
            if (!lease.IsAcquired)
            {
                if (_humanChallenge is not null)
                {
                    return HumanChallengeRequired();
                }

                var seconds = lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter)
                    ? Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds))
                    : (int)LariLoginIdentifierLimiter.Window.TotalSeconds;
                HttpContext.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
                return StatusCode(
                    StatusCodes.Status429TooManyRequests,
                    new { message = "Too many sign-in attempts. Try again later." });
            }
        }

        if (!humanVerified && await NeedsHumanChallengeAsync(tenantId, request.Credential, cancellationToken))
        {
            return HumanChallengeRequired();
        }

        var outcome = humanVerified
            ? await _authenticationService.AuthenticateHumanAsync(tenantId, request.Credential, request.Password, cancellationToken)
            : await _authenticationService.AuthenticateAsync(tenantId, request.Credential, request.Password, cancellationToken);
        if (outcome is null)
        {
            // The next try needs a new answer: tell the client now.
            if (await NeedsHumanChallengeAsync(tenantId, request.Credential, cancellationToken))
            {
                return HumanChallengeRequired();
            }

            return Unauthorized(new { message = "Invalid email, password, or tenant." });
        }

        if (outcome.MfaChallengeCode is not null)
        {
            return Ok(new { mfaRequired = true, mfaChallengeCode = outcome.MfaChallengeCode });
        }

        return outcome.Session is null
            ? Unauthorized(new { message = "Invalid email, password, or tenant." })
            : Ok(await outcome.Session.WithTenantPresentationAsync(_settings, cancellationToken));
    }

    private async ValueTask<bool> NeedsHumanChallengeAsync(string tenantId, string identifier, CancellationToken cancellationToken)
        => _humanChallenge is not null
            && await _authenticationService.NeedsHumanChallengeAsync(tenantId, identifier, _humanChallenge.AfterFailures, cancellationToken);

    private UnauthorizedObjectResult HumanChallengeRequired()
        => Unauthorized(new
        {
            message = "Confirm that you are a person to continue.",
            code = "human_challenge_required",
            provider = _humanChallenge!.Provider,
            siteKey = _humanChallenge.SiteKey
        });

    /// <summary>
    /// <c>POST api/auth/mfa/verify</c>. Anonymous, rate limited (<see cref="LariRateLimitPolicyNames.AuthPolicy"/>). Completes an MFA sign-in with the challenge code from
    /// <see cref="Login"/> and the one-time code of the second factor.
    /// </summary>
    /// <param name="request">Body <c>{ mfaChallengeCode, code }</c>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><c>200</c> with the authentication result; <c>401</c> <c>{ message }</c> for a wrong code or an expired or unknown challenge.</returns>
    [AllowAnonymous]
    [HttpPost("mfa/verify")]
    [RequestSizeLimit(AuthBodyLimitBytes)]
    [EnableRateLimiting(LariRateLimitPolicyNames.AuthPolicy)]
    public async Task<IActionResult> VerifyMfa(
        [FromBody] MfaVerifyRequest request,
        CancellationToken cancellationToken)
    {
        var result = await _authenticationService.VerifyMfaChallengeAsync(
            request.MfaChallengeCode,
            request.Code,
            cancellationToken);
        return result is null
            ? Unauthorized(new { message = "Invalid code or expired challenge." })
            : Ok(await result.WithTenantPresentationAsync(_settings, cancellationToken));
    }

    /// <summary>
    /// <c>POST api/auth/mfa/enroll</c>. Any authenticated user. Starts enrolling an authenticator app for the caller; the factor stays inactive
    /// until <see cref="ConfirmMfaEnrollment"/> succeeds.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><c>200</c> with the secret and the <c>otpauth</c> provisioning URI; <c>401</c> when the token has no tenant or user claim; <c>409</c>
    /// <c>{ message }</c> when MFA is already enabled or the host cannot encrypt the secret.</returns>
    [Authorize]
    [HttpPost("mfa/enroll")]
    public async Task<IActionResult> BeginMfaEnrollment(CancellationToken cancellationToken)
    {
        var (tenantId, userId) = GetCurrentIdentity();
        if (tenantId is null || userId is null)
        {
            return Unauthorized();
        }

        try
        {
            var result = await _authenticationService.BeginMfaEnrollmentAsync(
                tenantId,
                userId,
                cancellationToken);
            return Ok(result);
        }
        catch (InvalidOperationException exception)
        {
            return Conflict(new { message = exception.Message });
        }
    }

    /// <summary>
    /// <c>POST api/auth/mfa/enroll/confirm</c>. Any authenticated user. Activates the second factor with a code from the authenticator app.
    /// </summary>
    /// <param name="request">Body <c>{ code }</c>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><c>200</c> with the recovery codes (shown once); <c>400</c> <c>{ message }</c> for a wrong code or no pending enrollment; <c>401</c> without a tenant or user claim.</returns>
    [Authorize]
    [HttpPost("mfa/enroll/confirm")]
    public async Task<IActionResult> ConfirmMfaEnrollment(
        [FromBody] MfaCodeRequest request,
        CancellationToken cancellationToken)
    {
        var (tenantId, userId) = GetCurrentIdentity();
        if (tenantId is null || userId is null)
        {
            return Unauthorized();
        }

        var result = await _authenticationService.ConfirmMfaEnrollmentAsync(
            tenantId,
            userId,
            request.Code,
            cancellationToken);
        if (result is null)
        {
            return BadRequest(new { message = "Invalid code or no pending MFA enrollment." });
        }

        await RevokeOtherSessionsAsync(tenantId, userId);
        return Ok(result);
    }

    /// <summary>
    /// <c>POST api/auth/mfa/replace</c>. Any authenticated user with a second factor, rate limited
    /// (<see cref="LariRateLimitPolicyNames.AuthPolicy"/>). Starts the move to a new authenticator after checking a current code or a
    /// recovery code; finish with <see cref="ConfirmMfaEnrollment"/>, which also issues new recovery codes.
    /// </summary>
    /// <param name="request">Body <c>{ code }</c>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><c>200</c> with the new secret; <c>400</c> <c>{ message }</c> for an invalid code; <c>401</c> without a tenant or user claim.</returns>
    [Authorize]
    [HttpPost("mfa/replace")]
    [EnableRateLimiting(LariRateLimitPolicyNames.AuthPolicy)]
    public async Task<IActionResult> ReplaceMfa(
        [FromBody] MfaCodeRequest request,
        CancellationToken cancellationToken)
    {
        var (tenantId, userId) = GetCurrentIdentity();
        if (tenantId is null || userId is null)
        {
            return Unauthorized();
        }

        var result = await _authenticationService.BeginMfaReplacementAsync(tenantId, userId, request.Code, cancellationToken);
        return result is null ? BadRequest(new { message = "Invalid code." }) : Ok(result);
    }

    /// <summary>
    /// <c>POST api/auth/mfa/disable</c>. Any authenticated user, rate limited (<see cref="LariRateLimitPolicyNames.AuthPolicy"/>). Turns the caller's second
    /// factor off after checking a code; after too many wrong codes every code is refused for the lockout time.
    /// </summary>
    /// <param name="request">Body <c>{ code }</c>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><c>204</c> when disabled; <c>409</c> <c>mfa_required_for_administrator</c> when the host requires it of the account; <c>400</c> <c>{ message }</c> for an invalid code; <c>401</c> without a tenant or user claim.</returns>
    [Authorize]
    [HttpPost("mfa/disable")]
    [EnableRateLimiting(LariRateLimitPolicyNames.AuthPolicy)]
    public async Task<IActionResult> DisableMfa(
        [FromBody] MfaCodeRequest request,
        CancellationToken cancellationToken)
    {
        var (tenantId, userId) = GetCurrentIdentity();
        if (tenantId is null || userId is null)
        {
            return Unauthorized();
        }

        if (await GetCurrentProfileAsync(cancellationToken) is { MfaRequired: true })
        {
            return Conflict(new
            {
                message = "An administrator account cannot turn two-step verification off.",
                code = "mfa_required_for_administrator"
            });
        }

        var disabled = await _authenticationService.DisableMfaAsync(
            tenantId,
            userId,
            request.Code,
            cancellationToken);
        if (!disabled)
        {
            return BadRequest(new { message = "Invalid code." });
        }

        await RevokeOtherSessionsAsync(tenantId, userId);
        return NoContent();
    }

    /// <summary>
    /// <c>GET api/auth/me</c>. Any authenticated user. The caller's current access profile (resolved from the bearer token, else from the claims),
    /// enriched with the tenant's locale, currency and time zone.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><c>200</c> with the profile; <c>401</c> when no profile can be resolved.</returns>
    [Authorize]
    [HttpGet("me")]
    public async Task<IActionResult> Me(CancellationToken cancellationToken)
    {
        var profile = await GetCurrentProfileAsync(cancellationToken);
        return profile is null
            ? Unauthorized()
            : Ok(await profile.WithTenantPresentationAsync(_settings, cancellationToken));
    }

    /// <summary>Changes the display name of the signed-in user (the only editable profile field).</summary>
    [Authorize]
    [HttpPatch("me")]
    public async Task<IActionResult> UpdateMe(
        [FromBody] UpdateProfileRequest request,
        CancellationToken cancellationToken)
    {
        var (tenantId, userId) = GetCurrentIdentity();
        if (tenantId is null || userId is null)
        {
            return Unauthorized();
        }

        try
        {
            var profile = await _authenticationService.UpdateDisplayNameAsync(
                tenantId,
                userId,
                request.DisplayName,
                cancellationToken);
            return profile is null
                ? Unauthorized()
                : Ok(await profile.WithTenantPresentationAsync(_settings, cancellationToken));
        }
        catch (ArgumentException exception)
        {
            return BadRequest(new { message = exception.Message });
        }
        catch (NotSupportedException exception)
        {
            return StatusCode(StatusCodes.Status501NotImplemented, new { message = exception.Message });
        }
    }

    /// <summary>
    /// Changes the password of the signed-in user: the current password is verified, the other sessions are revoked and a
    /// fresh session is returned for the caller. The password never appears in a response, a log or the audit entry.
    /// </summary>
    [Authorize]
    [HttpPost("me/password")]
    [EnableRateLimiting(LariRateLimitPolicyNames.AuthPolicy)]
    public async Task<IActionResult> ChangePassword(
        [FromBody] ChangePasswordRequest request,
        CancellationToken cancellationToken)
    {
        var (tenantId, userId) = GetCurrentIdentity();
        if (tenantId is null || userId is null)
        {
            return Unauthorized();
        }

        try
        {
            var result = await _authenticationService.ChangePasswordAsync(
                tenantId,
                userId,
                request.CurrentPassword,
                request.NewPassword,
                cancellationToken);
            if (result.Session is not null)
            {
                return Ok(await result.Session.WithTenantPresentationAsync(_settings, cancellationToken));
            }

            return result.Failure switch
            {
                PasswordChangeFailure.InvalidCurrentPassword => StatusCode(
                    StatusCodes.Status403Forbidden,
                    new { message = result.Message, code = "invalid_current_password" }),
                PasswordChangeFailure.NoLocalPassword => Conflict(
                    new { message = result.Message, code = "no_local_password" }),
                _ => BadRequest(new { message = result.Message, code = "password_policy" })
            };
        }
        catch (NotSupportedException exception)
        {
            return StatusCode(StatusCodes.Status501NotImplemented, new { message = exception.Message });
        }
    }

    /// <summary>
    /// <c>POST api/auth/password/forgot</c>. Anonymous, rate limited. Sends a single-use reset token, through the host's
    /// <see cref="IPasswordResetNotifier"/>, to the account with the email or user name. The answer is <c>202</c> whether or not such an
    /// account exists. <c>404 password_recovery_not_configured</c> when the host registers no notifier.
    /// </summary>
    [AllowAnonymous]
    [HttpPost("password/forgot")]
    [RequestSizeLimit(AuthBodyLimitBytes)]
    [EnableRateLimiting(LariRateLimitPolicyNames.AuthPolicy)]
    public async Task<IActionResult> ForgotPassword(
        [FromBody] ForgotPasswordRequest request,
        CancellationToken cancellationToken)
    {
        if (_passwordResetNotifier is not { } notifier)
        {
            return NotFound(new { message = "Password recovery is not available on this host.", code = "password_recovery_not_configured" });
        }

        var globalSettings = await _globalSettings.GetAsync(cancellationToken);
        var tenantId = ResolveTenantId(globalSettings, request.TenantId);
        var tenantError = await ValidateTenantAsync(globalSettings, tenantId, request.TenantId, cancellationToken);
        if (tenantError is not null)
        {
            return tenantError;
        }

        var identifier = (request.Identifier ?? string.Empty).Trim().ToLowerInvariant();
        if (identifier.Length > 0)
        {
            var account = identifier.Contains('@', StringComparison.Ordinal)
                ? await _users.GetByEmailAsync(tenantId, identifier, cancellationToken)
                : await _users.GetByUserNameAsync(tenantId, identifier, cancellationToken);
            if (account is not null
                && await _authenticationService.CreatePasswordResetAsync(
                    tenantId, account.Profile.UserId, account.Profile.UserId, SelfServiceResetLifetime, cancellationToken) is { } ticket)
            {
                var notification = new PasswordResetNotification(
                    tenantId, account.Profile.UserId, account.Profile.Email, account.Profile.DisplayName, ticket.Token, ticket.ExpiresAt);
                // Not awaited: the time a delivery takes would tell whether the account exists.
                _ = Task.Run(() => SendPasswordResetAsync(notifier, notification), CancellationToken.None);
            }
        }

        return Accepted();
    }

    /// <summary>
    /// <c>POST api/auth/password/reset</c>. Anonymous, rate limited. Sets a new password with a reset token (from the recovery message or
    /// from an administrator), ends every session of the user in the tenant and returns <c>204</c>; the user signs in again, with their
    /// second factor when they have one. <c>400</c> <c>invalid_reset_token</c> or <c>password_policy</c>.
    /// </summary>
    [AllowAnonymous]
    [HttpPost("password/reset")]
    [RequestSizeLimit(AuthBodyLimitBytes)]
    [EnableRateLimiting(LariRateLimitPolicyNames.AuthPolicy)]
    public async Task<IActionResult> ResetPassword(
        [FromBody] ResetPasswordRequest request,
        CancellationToken cancellationToken)
    {
        var globalSettings = await _globalSettings.GetAsync(cancellationToken);
        var tenantId = ResolveTenantId(globalSettings, request.TenantId);
        var tenantError = await ValidateTenantAsync(globalSettings, tenantId, request.TenantId, cancellationToken);
        if (tenantError is not null)
        {
            return tenantError;
        }

        try
        {
            var result = await _authenticationService.ResetPasswordAsync(tenantId, request.Token, request.NewPassword, cancellationToken);
            return result.Failure switch
            {
                null => NoContent(),
                PasswordChangeFailure.PolicyViolation => BadRequest(new { message = result.Message, code = "password_policy" }),
                _ => BadRequest(new { message = result.Message, code = "invalid_reset_token" })
            };
        }
        catch (NotSupportedException exception)
        {
            return StatusCode(StatusCodes.Status501NotImplemented, new { message = exception.Message });
        }
    }

    private async Task SendPasswordResetAsync(IPasswordResetNotifier notifier, PasswordResetNotification notification)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await notifier.SendAsync(notification, timeout.Token);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Only the type: a delivery error may quote the address or the message, and the message carries the token.
            _logger.LogError("The password reset message for tenant {TenantId} could not be sent ({Error}).", notification.TenantId, exception.GetType().Name);
        }
    }

    /// <summary>
    /// The display preferences of the signed-in user in the current tenant: <c>{ preferences: {}, updatedAt: null }</c> when none
    /// was saved (never 404). A host without a preferences store answers 501.
    /// </summary>
    [Authorize]
    [HttpGet("me/preferences")]
    public async Task<IActionResult> GetPreferences(CancellationToken cancellationToken)
    {
        var (tenantId, userId) = GetCurrentIdentity();
        if (tenantId is null || userId is null)
        {
            return Unauthorized();
        }

        if (_preferences is null)
        {
            return PreferencesNotSupported();
        }

        var document = await _preferences.GetAsync(tenantId, userId, cancellationToken);
        return Ok(new PreferencesResponse(
            document?.Values ?? new Dictionary<string, string>(),
            document?.UpdatedAt));
    }

    /// <summary>
    /// Replaces the display preferences of the signed-in user in the current tenant (last write wins). Only the whitelisted keys
    /// and values of <see cref="UserPreferencesPolicy"/> are accepted (400 otherwise) and the body is at most 4 KB (413).
    /// </summary>
    [Authorize]
    [HttpPut("me/preferences")]
    [RequestSizeLimit(UserPreferencesPolicy.MaxDocumentBytes)]
    [TypeFilter(typeof(RequestTooLargeExceptionFilter))]
    public async Task<IActionResult> PutPreferences(
        [FromBody] UpdatePreferencesRequest request,
        CancellationToken cancellationToken)
    {
        var (tenantId, userId) = GetCurrentIdentity();
        if (tenantId is null || userId is null)
        {
            return Unauthorized();
        }

        if (_preferences is null)
        {
            return PreferencesNotSupported();
        }

        if (Request.ContentLength > UserPreferencesPolicy.MaxDocumentBytes)
        {
            return StatusCode(
                StatusCodes.Status413PayloadTooLarge,
                new { message = $"The preferences document is limited to {UserPreferencesPolicy.MaxDocumentBytes} bytes." });
        }

        var error = UserPreferencesPolicy.Validate(request?.Preferences);
        if (error is not null)
        {
            return BadRequest(new { message = error });
        }

        var values = request!.Preferences!.ToDictionary(pair => pair.Key, pair => pair.Value!, StringComparer.Ordinal);
        var stored = await _preferences.GetAsync(tenantId, userId, cancellationToken);
        foreach (var (key, value) in stored?.Values ?? new Dictionary<string, string>())
        {
            if (key.StartsWith(UserPreferencesPolicy.WhatsAppKeyPrefix, StringComparison.Ordinal)
                || key.StartsWith(UserPreferencesPolicy.MemoryKeyPrefix, StringComparison.Ordinal))
            {
                values.TryAdd(key, value);
            }
        }

        var saved = await _preferences.UpsertAsync(
            new UserPreferences(tenantId, userId, values, DateTimeOffset.UtcNow),
            cancellationToken);
        return Ok(new PreferencesResponse(saved.Values, saved.UpdatedAt));
    }

    private ObjectResult PreferencesNotSupported()
        => StatusCode(
            StatusCodes.Status501NotImplemented,
            new { message = "This host does not store user preferences." });

    /// <summary>
    /// <c>GET api/auth/roles</c>. Any authenticated user. The role names the caller holds in the tenant of the token.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><c>200</c> with the list of roles (empty when unknown); <c>401</c> without a tenant or user claim.</returns>
    [Authorize]
    [HttpGet("roles")]
    public async Task<IActionResult> Roles(CancellationToken cancellationToken)
    {
        var tenantId = User.FindFirstValue(LariClaimTypes.TenantId);
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (tenantId is null || userId is null)
        {
            return Unauthorized();
        }

        return Ok(await _authenticationService.GetRolesAsync(
            tenantId,
            userId,
            cancellationToken));
    }

    /// <summary>
    /// <c>GET api/auth/access-help</c>. Any authenticated user. What a person needs to ask for access to a page: the display names of
    /// the active Administrators of the caller's tenant (no ids or addresses) and the labels of the permissions asked about.
    /// </summary>
    /// <param name="permission">Permission ids to name (query string, repeatable; at most 20 are answered).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><c>200</c> with <c>{ administrators, permissions: [{ id, label }] }</c>; <c>401</c> without a tenant claim.</returns>
    [Authorize]
    [HttpGet("access-help")]
    public async Task<IActionResult> AccessHelp([FromQuery] string[]? permission, CancellationToken cancellationToken)
    {
        var tenantId = User.FindFirstValue(LariClaimTypes.TenantId);
        if (tenantId is null)
        {
            return Unauthorized();
        }

        var users = await _access.DescribeUsersAsync(
            tenantId,
            await _users.ListProfilesAsync(tenantId, cancellationToken),
            cancellationToken);
        var administrators = users
            .Where(user => user.IsActive && user.Roles.Contains(LariRoles.Administrator, StringComparer.OrdinalIgnoreCase))
            .Select(user => user.DisplayName)
            .Where(name => !string.IsNullOrWhiteSpace(name) && !IsTestAccountName(name))
            .Order(StringComparer.CurrentCultureIgnoreCase)
            .Take(5)
            .ToArray();

        var known = _catalog is null || permission is not { Length: > 0 }
            ? []
            : await KnownPermissionsAsync(_catalog, tenantId, cancellationToken);
        var permissions = (permission ?? [])
            .Take(20)
            .Select(id => new
            {
                id,
                label = known.FirstOrDefault(entry => string.Equals(entry.Id, id, StringComparison.OrdinalIgnoreCase))?.Label ?? id
            })
            .ToArray();

        return Ok(new { administrators, permissions });
    }

    /// <summary>
    /// A throwaway or test account by its name (the console's test-data rule plus the "Disposable ..." and "Eval ..." users of the
    /// automated checks): nobody can be asked for access through it.
    /// </summary>
    internal static bool IsTestAccountName(string name) =>
        Regex.IsMatch(name, @"(?<![\p{L}\p{N}])(?:QA|TESTE|EVAL|LIVETEST|[Ll]ivetest)(?![\p{L}\p{N}])|^(?:[Dd]isposable|[Ee]val)\s", RegexOptions.None, TimeSpan.FromSeconds(1));

    private static async Task<IReadOnlyList<PermissionCatalogEntry>> KnownPermissionsAsync(
        IPermissionCatalog catalog,
        string tenantId,
        CancellationToken cancellationToken)
    {
        var snapshot = await catalog.GetAsync(tenantId, cancellationToken);
        return snapshot.Areas.SelectMany(area => area.Permissions).Concat(snapshot.HostLevel).ToArray();
    }

    /// <summary>
    /// <c>GET api/auth/tenants</c>. Any authenticated user. The active tenants the caller is a member of (inactive or missing tenants are skipped),
    /// with the caller's effective access in each.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// <c>200</c> with a list of <c>{ tenantId, displayName, isFirst, profileIds, profiles, roles, permissions }</c> (effective values, not the stored membership copy);
    /// <c>401</c> without a user claim.
    /// </returns>
    [Authorize]
    [HttpGet("tenants")]
    public async Task<IActionResult> Tenants(CancellationToken cancellationToken)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId is null)
        {
            return Unauthorized();
        }

        var memberships = await _memberships.ListByUserAsync(
            userId,
            cancellationToken: cancellationToken);
        var tenants = new List<object>(memberships.Count);
        foreach (var membership in memberships)
        {
            var tenant = await _tenants.GetAsync(
                membership.TenantId,
                cancellationToken);
            if (tenant is null || tenant.Status != TenantStatus.Active)
            {
                continue;
            }

            // Effective values (roles are the built-in profile names, permissions the union), never the stored membership copy.
            var effective = await _access.DescribeUserAsync(
                tenant.Id,
                new UserAccessProfile(userId, tenant.Id, string.Empty, string.Empty, [], [], membership.IsActive, membership.CreatedAt, membership.UpdatedAt),
                cancellationToken);
            tenants.Add(new
            {
                tenantId = tenant.Id,
                displayName = tenant.DisplayName,
                isFirst = tenant.IsFirst,
                profileIds = effective.ProfileIds,
                profiles = effective.Profiles,
                roles = effective.Roles,
                permissions = effective.Permissions
            });
        }

        return Ok(tenants);
    }

    /// <summary>
    /// <c>POST api/auth/switch-tenant</c>. Any authenticated user. Issues a session in another tenant the caller belongs to. The sessions of the
    /// previous tenant are revoked when the tenant changes, and a <c>TenantSwitched</c> audit entry is written.
    /// </summary>
    /// <param name="request">Body <c>{ tenantId }</c> (ignored in single-tenant mode).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// <c>200</c> with the authentication result for the new tenant; <c>401</c> for an invalid or inactive tenant or when no session can be issued;
    /// <c>403</c> (forbid) when the caller has no active membership in the target tenant.
    /// </returns>
    [Authorize]
    [HttpPost("switch-tenant")]
    public async Task<IActionResult> SwitchTenant(
        [FromBody] SwitchTenantRequest request,
        CancellationToken cancellationToken)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId is null)
        {
            return Unauthorized();
        }

        var globalSettings = await _globalSettings.GetAsync(cancellationToken);
        var tenantId = ResolveTenantId(globalSettings, request.TenantId);
        var tenantError = await ValidateTenantAsync(
            globalSettings,
            tenantId,
            request.TenantId,
            cancellationToken);
        if (tenantError is not null)
        {
            return tenantError;
        }

        var membership = await _memberships.GetAsync(
            userId,
            tenantId,
            cancellationToken);
        if (membership is null || !membership.IsActive)
        {
            return Forbid();
        }

        var previousTenantId = User.FindFirstValue(LariClaimTypes.TenantId);
        var session = await _authenticationService.IssueSessionAsync(
            tenantId,
            userId,
            cancellationToken);
        if (session is null)
        {
            return Unauthorized();
        }

        if (!string.IsNullOrWhiteSpace(previousTenantId)
            && !previousTenantId.Equals(tenantId, StringComparison.OrdinalIgnoreCase))
        {
            await _authenticationService.RevokeTenantSessionsAsync(
                userId,
                previousTenantId,
                cancellationToken);
        }

        await _audit.RecordAsync(
            new SecurityAuditEntry(
                Guid.CreateVersion7(),
                tenantId,
                userId,
                userId,
                SecurityAuditAction.TenantSwitched,
                $"Switched from tenant '{User.FindFirstValue(LariClaimTypes.TenantId) ?? "unknown"}'.",
                DateTimeOffset.UtcNow),
            cancellationToken);
        return Ok(await session.WithTenantPresentationAsync(_settings, cancellationToken));
    }

    /// <summary>
    /// <c>GET api/auth/profiles</c>. Requires the <c>lari.profiles.manage</c> permission. Lists the users of the caller's tenant with their effective access.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><c>200</c> with the described users; <c>401</c> without a tenant claim; <c>403</c> <c>permission_required</c> without the permission.</returns>
    [Authorize(Policy = LariPermissions.ProfilesManage)]
    [HttpGet("profiles")]
    public async Task<IActionResult> Profiles(CancellationToken cancellationToken)
    {
        var tenantId = User.FindFirstValue(LariClaimTypes.TenantId);
        return tenantId is null
            ? Unauthorized()
            : Ok(await _access.DescribeUsersAsync(
                tenantId,
                await _users.ListProfilesAsync(tenantId, cancellationToken),
                cancellationToken));
    }

    /// <summary>
    /// <c>POST api/auth/profiles</c>. Requires the <c>lari.profiles.manage</c> permission. Creates a user in the caller's tenant with the given
    /// access profiles (ids are normalized and de-duplicated; no host-level grants are given).
    /// </summary>
    /// <param name="request">Body <c>{ email, displayName, password, profileIds, userName? }</c>; unknown members are rejected.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// <c>200</c> with the created access profile. <c>400</c> <c>{ message }</c> for invalid input or a taken email or user name; the access failure
    /// status and <c>{ message, code }</c> when the caller may not assign the profiles; <c>401</c> without a tenant claim; <c>403</c> <c>permission_required</c> without the permission.
    /// </returns>
    [Authorize(Policy = LariPermissions.ProfilesManage)]
    [HttpPost("profiles")]
    public async Task<IActionResult> Register(
        [FromBody] RegisterProfileRequest request,
        CancellationToken cancellationToken)
    {
        var tenantId = User.FindFirstValue(LariClaimTypes.TenantId);
        if (tenantId is null)
        {
            return Unauthorized();
        }

        var profileIds = (request.ProfileIds ?? [])
            .Select(AccessProfileRules.NormalizeId)
            .Where(id => id.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var failure = await _access.ValidateAssignmentAsync(
            AccessCaller.FromPrincipal(User),
            tenantId,
            [],
            profileIds,
            cancellationToken);
        if (failure is not null)
        {
            return AccessResponses.ToActionResult(failure);
        }

        try
        {
            // Host-level grants are never given at registration; they are the host administrator's (tenant access route).
            var profile = await _authenticationService.RegisterAsync(
                new RegisterUserCommand(
                    tenantId,
                    request.Email,
                    request.DisplayName,
                    request.Password,
                    profileIds,
                    null,
                    request.UserName),
                cancellationToken);
            return Ok(profile);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return BadRequest(new { message = exception.Message });
        }
    }

    /// <summary>
    /// <c>POST api/auth/logout</c>. Any authenticated user. Ends the session of the bearer token used for the call.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><c>204</c> always (an unknown token is ignored).</returns>
    [Authorize]
    [HttpPost("logout")]
    public async Task<IActionResult> Logout(CancellationToken cancellationToken)
    {
        var token = BearerTokenReader.Read(Request.Headers.Authorization.ToString());
        if (token is not null)
        {
            await _authenticationService.SignOutAsync(token, cancellationToken);
            var (tenantId, userId) = GetCurrentIdentity();
            if (tenantId is not null && userId is not null)
            {
                await RecordSessionEndAsync(tenantId, userId, SecurityAuditAction.SignedOut, "Signed out; this session was ended.");
            }
        }

        return NoContent();
    }

    /// <summary>
    /// <c>POST api/auth/logout-all</c>. Any authenticated user. Ends every session of the caller in the current tenant, this one included.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><c>204</c>; <c>401</c> without a tenant or user claim.</returns>
    [Authorize]
    [HttpPost("logout-all")]
    public async Task<IActionResult> LogoutAll(CancellationToken cancellationToken)
    {
        var (tenantId, userId) = GetCurrentIdentity();
        if (tenantId is null || userId is null)
        {
            return Unauthorized();
        }

        await _authenticationService.RevokeTenantSessionsAsync(userId, tenantId, cancellationToken);
        // Linked voice devices act as the user too. Not cancellable: the sessions have already ended.
        if (HttpContext.RequestServices?.GetService<OAuthServerService>() is { } linking)
        {
            await linking.RevokeUserDevicesAsync(tenantId, userId, "Signed out everywhere.", CancellationToken.None);
        }

        await RecordSessionEndAsync(tenantId, userId, SecurityAuditAction.SignedOutEverywhere, "Signed out everywhere; every session was ended.");
        return NoContent();
    }

    /// <summary>
    /// <c>GET api/auth/sessions</c>. Any authenticated user. The caller's signed-in browsers and devices in the current tenant,
    /// the one in use first. Each has an <c>id</c> (not the token), the browser as it named itself, a partly hidden network, when it
    /// signed in, when it was last used and whether it is this one.
    /// </summary>
    /// <returns><c>200</c>; <c>401</c> without a tenant or user claim; <c>501</c> when the store cannot list sessions.</returns>
    [Authorize]
    [HttpGet("sessions")]
    public async Task<IActionResult> ListSessions(CancellationToken cancellationToken)
    {
        var (tenantId, userId) = GetCurrentIdentity();
        if (tenantId is null || userId is null)
        {
            return Unauthorized();
        }

        var sessions = _sessions is null ? null : await _sessions.ListForUserTenantAsync(userId, tenantId, cancellationToken);
        if (sessions is null)
        {
            return SessionListNotSupported();
        }

        var current = CurrentSessionHash();
        return Ok(sessions
            .OrderByDescending(session => session.TokenHash == current)
            .ThenByDescending(session => session.LastSeenAt ?? session.CreatedAt)
            .Select(session => new SignedInSessionResponse(
                SessionClients.PublicId(session.TokenHash), session.UserAgent, session.Network, session.CreatedAt,
                session.LastSeenAt, session.TokenHash == current))
            .ToArray());
    }

    /// <summary>
    /// <c>DELETE api/auth/sessions/{id}</c>. Any authenticated user. Signs one of the caller's own sessions out; linked voice devices
    /// are not affected.
    /// </summary>
    /// <returns><c>204</c>; <c>404</c> when the caller has no such session; <c>401</c> without a tenant or user claim; <c>501</c> when
    /// the store cannot list sessions.</returns>
    [Authorize]
    [HttpDelete("sessions/{id}")]
    public async Task<IActionResult> EndSession(string id, CancellationToken cancellationToken)
    {
        var (tenantId, userId) = GetCurrentIdentity();
        if (tenantId is null || userId is null)
        {
            return Unauthorized();
        }

        var sessions = _sessions is null ? null : await _sessions.ListForUserTenantAsync(userId, tenantId, cancellationToken);
        if (sessions is null)
        {
            return SessionListNotSupported();
        }

        var session = sessions.FirstOrDefault(candidate => SessionClients.PublicId(candidate.TokenHash) == id);
        if (session is null)
        {
            return NotFound();
        }

        await _sessions!.RevokeAsync(session.TokenHash, cancellationToken);
        await RecordSessionEndAsync(tenantId, userId, SecurityAuditAction.SignedOut, "Signed one device out from the list of devices.");
        return NoContent();
    }

    private string? CurrentSessionHash()
        => BearerTokenReader.Read(Request.Headers.Authorization.ToString()) is { } token
            ? PasswordAuthenticationService.HashToken(token)
            : null;

    private ObjectResult SessionListNotSupported()
        => StatusCode(StatusCodes.Status501NotImplemented, new { message = "This host cannot list sessions." });

    // A change of the second factor ends every other session. The store revokes by user, so the caller's session is read first
    // and written back. Not cancellable: the factor has already changed.
    private async ValueTask RevokeOtherSessionsAsync(string tenantId, string userId)
    {
        if (_sessions is null)
        {
            return;
        }

        var token = BearerTokenReader.Read(Request.Headers.Authorization.ToString());
        var current = token is null
            ? null
            : await _sessions.GetAsync(PasswordAuthenticationService.HashToken(token), CancellationToken.None);
        await _authenticationService.RevokeTenantSessionsAsync(userId, tenantId, CancellationToken.None);
        if (current is not null)
        {
            await _sessions.SetAsync(current, CancellationToken.None);
        }

        await RecordSessionEndAsync(tenantId, userId, SecurityAuditAction.OtherSessionsRevoked, "Two-step verification changed; the other sessions were revoked.");
    }

    // Not cancellable: the sessions have already ended. The detail is a fixed sentence, so no token reaches the entry.
    private async ValueTask RecordSessionEndAsync(string tenantId, string userId, SecurityAuditAction action, string detail)
    {
        var client = SecurityAuditOrigin.Current;
        var agent = client?.UserAgent is { Length: > 0 } raw ? new string(raw.Where(character => !char.IsControl(character)).Take(256).ToArray()) : null;
        await _audit.RecordAsync(
            new SecurityAuditEntry(Guid.CreateVersion7(), tenantId, userId, userId, action, detail, DateTimeOffset.UtcNow)
            {
                SourceIp = client?.SourceIp,
                UserAgent = agent
            },
            CancellationToken.None);
    }

    private async ValueTask<UserAccessProfile?> GetCurrentProfileAsync(
        CancellationToken cancellationToken)
    {
        var token = BearerTokenReader.Read(Request.Headers.Authorization.ToString());
        if (token is not null)
        {
            return await _authenticationService.GetAccessProfileAsync(
                token,
                cancellationToken);
        }

        var tenantId = User.FindFirstValue(LariClaimTypes.TenantId);
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (tenantId is null || userId is null)
        {
            return null;
        }

        var account = await _users.GetByIdAsync(tenantId, userId, cancellationToken);
        return account is null
            ? null
            : await _access.DescribeUserAsync(tenantId, account.Profile, cancellationToken);
    }

    private (string? TenantId, string? UserId) GetCurrentIdentity()
        => (User.FindFirstValue(LariClaimTypes.TenantId), User.FindFirstValue(ClaimTypes.NameIdentifier));

    private static string ResolveTenantId(
        GlobalSystemSettings settings,
        string? requestedTenantId)
        => settings.TenantMode == TenantMode.SingleTenant
            ? settings.FirstTenantId
            : NormalizeTenant(requestedTenantId);

    private async ValueTask<IActionResult?> ValidateTenantAsync(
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
            return Unauthorized(new { message = "Invalid tenant." });
        }

        var tenant = await _tenants.GetAsync(tenantId, cancellationToken);
        if (tenant is null || tenant.Status != TenantStatus.Active)
        {
            return Unauthorized(new { message = "Invalid or inactive tenant." });
        }

        return null;
    }

    private static string NormalizeTenant(string? tenantId)
        => string.IsNullOrWhiteSpace(tenantId)
            ? "default"
            : tenantId.Trim().ToLowerInvariant();

    /// <summary>
    /// Tenant bootstrap is self-service by default: any unclaimed tenant id can be
    /// bootstrapped by whoever gets there first, with no separate reservation step. Deployments
    /// that need to restrict this (e.g. pre-provisioned tenants only) can opt in by setting
    /// <c>Authentication:TenantBootstrapAllowlist</c> to a comma-separated list of tenant ids —
    /// unset (the default) preserves the existing open behavior (S7.5).
    /// </summary>
    /// <summary><c>Authentication:BootstrapRestrictedPermissions</c>: comma-separated ids of grant-restricted permissions for the first administrator (empty by default).</summary>
    private IReadOnlyList<string> ReadBootstrapRestrictedPermissions()
        => (_configuration["Authentication:BootstrapRestrictedPermissions"] ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToArray();

    // Compared as digests, so the time taken says nothing about the code or its length.
    private bool IsBootstrapCodeAccepted(string? code)
    {
        var expected = _configuration["Authentication:BootstrapToken"]?.Trim();
        return string.IsNullOrEmpty(expected)
            || System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(expected)),
                System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(code?.Trim() ?? string.Empty)));
    }

    private bool IsTenantBootstrapAllowed(string normalizedTenantId)
    {
        var allowlist = _configuration["Authentication:TenantBootstrapAllowlist"];
        if (string.IsNullOrWhiteSpace(allowlist))
        {
            return true;
        }

        return allowlist
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(allowedTenantId => string.Equals(allowedTenantId, normalizedTenantId, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>Body of <c>POST api/auth/login</c>.</summary>
/// <param name="TenantId">Tenant to sign into; ignored in single-tenant mode.</param>
/// <param name="Email">Email used as identifier when no other identifier is given.</param>
/// <param name="UserName">User name used as identifier when <paramref name="Identifier"/> is not given.</param>
/// <param name="Identifier">Email or user name; takes precedence over the other two.</param>
/// <param name="Password">The password; never logged.</param>
/// <param name="ChallengeToken">Answer of the human challenge, after a <c>human_challenge_required</c>.</param>
public sealed record LoginRequest(
    string TenantId,
    string? Email,
    string? UserName,
    string? Identifier,
    string Password,
    string? ChallengeToken = null)
{
    /// <summary>The credential passed to the authentication service: <c>Identifier</c>, else <c>UserName</c>, else <c>Email</c>, else an empty string.</summary>
    public string Credential
        => Identifier ?? UserName ?? Email ?? string.Empty;
}

/// <summary>Body of <c>POST api/auth/switch-tenant</c>.</summary>
/// <param name="TenantId">Id of the tenant to switch to.</param>
public sealed record SwitchTenantRequest(string TenantId);

/// <summary>Body of <c>POST api/auth/bootstrap</c>.</summary>
/// <param name="TenantId">Tenant to bootstrap (trimmed and lower-cased; <c>default</c> when blank).</param>
/// <param name="UserName">User name of the first administrator.</param>
/// <param name="Email">Email of the first administrator.</param>
/// <param name="DisplayName">Display name of the first administrator.</param>
/// <param name="Password">Password of the first administrator; subject to the password policy.</param>
/// <param name="BootstrapCode">The setup code, when the host sets <c>Authentication:BootstrapToken</c>. Never logged.</param>
public sealed record BootstrapRequest(
    string TenantId,
    string UserName,
    string Email,
    string DisplayName,
    string Password,
    string? BootstrapCode = null)
{
    /// <summary>Prints neither the password nor the setup code.</summary>
    public override string ToString() => $"BootstrapRequest {{ TenantId = {TenantId}, UserName = {UserName}, <redacted> }}";
}

/// <summary>A new user created by an administrator. <c>profileIds</c> replaces <c>roles</c> and <c>permissions</c>; the type is closed (unknown members are a 400).</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RegisterProfileRequest(
    string Email,
    string DisplayName,
    string Password,
    IReadOnlyList<string> ProfileIds,
    string? UserName = null);

/// <summary>Body of <c>POST api/auth/register</c> (self-registration).</summary>
/// <param name="TenantId">Tenant to join; ignored in single-tenant mode.</param>
/// <param name="UserName">Requested user name.</param>
/// <param name="Email">Email of the new user.</param>
/// <param name="DisplayName">Display name of the new user.</param>
/// <param name="Password">Password; subject to the password policy.</param>
public sealed record SelfRegistrationRequest(
    string TenantId,
    string UserName,
    string Email,
    string DisplayName,
    string Password);

/// <summary>Body of <c>POST api/auth/password/forgot</c>.</summary>
/// <param name="TenantId">Tenant of the account; ignored in single-tenant mode.</param>
/// <param name="Identifier">Email or user name.</param>
public sealed record ForgotPasswordRequest(string TenantId, string Identifier);

/// <summary>Body of <c>POST api/auth/password/reset</c>.</summary>
/// <param name="TenantId">Tenant of the account; ignored in single-tenant mode.</param>
/// <param name="Token">The single-use reset token.</param>
/// <param name="NewPassword">The new password; subject to the password policy.</param>
public sealed record ResetPasswordRequest(string TenantId, string Token, string NewPassword);

/// <summary>Body of <c>POST api/auth/mfa/verify</c>.</summary>
/// <param name="MfaChallengeCode">Challenge code returned by the login call that required MFA.</param>
/// <param name="Code">One-time code from the user's authenticator app.</param>
public sealed record MfaVerifyRequest(string MfaChallengeCode, string Code);

/// <summary>Body of the MFA enrollment confirmation and disable calls.</summary>
/// <param name="Code">One-time code from the user's authenticator app.</param>
public sealed record MfaCodeRequest(string Code);

/// <summary>Body of <c>PATCH api/auth/me</c>.</summary>
/// <param name="DisplayName">The new display name.</param>
public sealed record UpdateProfileRequest(string DisplayName);

/// <summary>One signed-in browser or device, as <c>GET /api/auth/sessions</c> returns it.</summary>
public sealed record SignedInSessionResponse(
    string Id, string? UserAgent, string? Network, DateTimeOffset CreatedAt, DateTimeOffset? LastSeenAt, bool Current);

/// <summary>Body of <c>PUT /api/auth/me/preferences</c>: a flat map of whitelisted keys to whitelisted values.</summary>
public sealed record UpdatePreferencesRequest(Dictionary<string, string?>? Preferences);

/// <summary>Response of the preferences routes (<c>GET</c> and <c>PUT api/auth/me/preferences</c>).</summary>
/// <param name="Preferences">Saved whitelisted preference keys and values (empty when none were saved).</param>
/// <param name="UpdatedAt">When the document was last saved, or <see langword="null"/> when none was saved.</param>
public sealed record PreferencesResponse(IReadOnlyDictionary<string, string> Preferences, DateTimeOffset? UpdatedAt);

/// <summary>Body of <c>POST api/auth/me/password</c>.</summary>
/// <param name="CurrentPassword">The current password, verified before the change.</param>
/// <param name="NewPassword">The new password; subject to the password policy. Never logged (<c>ToString</c> is redacted).</param>
public sealed record ChangePasswordRequest(string CurrentPassword, string NewPassword)
{
    /// <summary>Prints no member: the record carries two passwords and must never reach a log.</summary>
    public override string ToString() => "ChangePasswordRequest { <redacted> }";
}

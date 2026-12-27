using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Authentication;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.OAuthServer;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Runtime.Identity.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Lari.AI.Extensions.Web.OAuthServer;

internal sealed record AuthorizeRequest(string ClientId, string RedirectUri, string? State, string Scope, string CodeChallenge);

internal enum SignInStage
{
    Password,
    SecondFactor,
    Consent
}

// The server-side state of one authorization page, kept in the single-use code store under the hash of the id in the form.
internal sealed record AuthorizeTransaction(
    AuthorizeRequest Request,
    string TenantId,
    string BrowserHash,
    SignInStage Stage,
    string? MfaChallenge,
    string? UserId,
    int Failures,
    DateTimeOffset ExpiresAt,
    string? CredentialStamp = null);

internal sealed record TokenResponse(string AccessToken, int ExpiresIn, string RefreshToken, string Scope);

internal sealed class OAuthServerService : IOAuthAccessTokenValidator
{
    internal static readonly TimeSpan TransactionLifetime = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(2);
    internal static readonly TimeSpan AccessLifetime = TimeSpan.FromHours(1);
    internal static readonly TimeSpan RefreshLifetime = TimeSpan.FromDays(90);
    // A client that lost the answer to a refresh may send the old token again; after this it counts as a stolen copy.
    internal static readonly TimeSpan RefreshRetryGrace = TimeSpan.FromSeconds(60);
    internal const int MaxSecondFactorFailures = 5;
    internal const int MaxRedirectUris = 10;

    private static readonly TimeSpan LastUsedStep = TimeSpan.FromMinutes(5);
    private static readonly string UnknownClientSecretHash = Hash(PasswordAuthenticationService.CreateOpaqueToken());

    private readonly IServiceProvider _services;
    private readonly IOptions<LariOAuthServerOptions> _options;
    private readonly TimeProvider _clock;

    public OAuthServerService(IServiceProvider services, IOptions<LariOAuthServerOptions> options, TimeProvider? clock = null)
    {
        _services = services;
        _options = options;
        _clock = clock ?? TimeProvider.System;
    }

    public bool Enabled => _options.Value.Enabled;

    private IOAuthServerStore Store => _services.GetRequiredService<IOAuthServerStore>();

    private IExternalSignInCodeStore Codes => _services.GetRequiredService<IExternalSignInCodeStore>();

    private ILariAuthenticationService Authentication => _services.GetRequiredService<ILariAuthenticationService>();

    private DateTimeOffset Now => _clock.GetUtcNow();

    internal static string Hash(string value) => PasswordAuthenticationService.HashToken(value);

    internal static bool FixedEquals(string left, string right)
        => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(left), Encoding.UTF8.GetBytes(right));

    // ----- clients -----

    public ValueTask<OAuthLinkClient?> GetClientByTenantAsync(string tenantId, CancellationToken cancellationToken)
        => Store.GetClientByTenantAsync(tenantId, cancellationToken);

    public ValueTask<OAuthLinkClient?> FindClientAsync(string? clientId, CancellationToken cancellationToken)
        => string.IsNullOrEmpty(clientId) || clientId.Length > 128
            ? ValueTask.FromResult<OAuthLinkClient?>(null)
            : Store.GetClientAsync(clientId, cancellationToken);

    public async ValueTask<OAuthLinkClient?> AuthenticateClientAsync(string? clientId, string? secret, CancellationToken cancellationToken)
    {
        var client = await FindClientAsync(clientId, cancellationToken);
        // Hashed and compared also for an unknown client, so both refusals cost the same.
        var matches = FixedEquals(Hash(secret ?? string.Empty), client?.SecretHash ?? UnknownClientSecretHash);
        return matches && !string.IsNullOrEmpty(secret) ? client : null;
    }

    // Returns the problem with a redirect URI, or null.
    public string? RedirectUriProblem(string uri)
    {
        if (string.IsNullOrWhiteSpace(uri) || uri.Length > 512 || uri.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))
            || uri.Contains('*') || uri.Contains('#') || uri.Contains('\\')
            || !Uri.TryCreate(uri, UriKind.Absolute, out var parsed))
        {
            return "A redirect URL must be a complete https address without wildcard or fragment.";
        }

        if (parsed.Scheme != Uri.UriSchemeHttps || !parsed.IsDefaultPort || parsed.UserInfo.Length > 0)
        {
            return "A redirect URL must use https on the default port, without a user name.";
        }

        return _options.Value.AllowedRedirectHosts.Contains(parsed.Host, StringComparer.OrdinalIgnoreCase)
            ? null
            : "The host of this redirect URL is not one this installation accepts.";
    }

    public bool IsRegisteredRedirect(OAuthLinkClient client, string? redirectUri)
        => redirectUri is not null
            && client.RedirectUris.Contains(redirectUri, StringComparer.Ordinal)
            // Checked again, so narrowing the accepted hosts also stops URIs saved before.
            && RedirectUriProblem(redirectUri) is null;

    public async ValueTask<OAuthLinkClient?> SetRedirectUrisAsync(
        string tenantId, string actorId, IReadOnlyList<string> redirectUris, CancellationToken cancellationToken)
    {
        if (await Store.GetClientByTenantAsync(tenantId, cancellationToken) is not { } client)
        {
            return null;
        }

        client = client with { RedirectUris = redirectUris.Distinct(StringComparer.Ordinal).ToArray(), UpdatedAt = Now, UpdatedBy = actorId };
        await Store.SaveClientAsync(client, cancellationToken);
        await AuditAsync(tenantId, actorId, client.ClientId, SecurityAuditAction.OAuthClientChanged, "Redirect URLs changed.", cancellationToken);
        return client;
    }

    // A new client id and secret. Every device linked with the previous client is revoked.
    public async ValueTask<(OAuthLinkClient Client, string Secret)> CreateClientAsync(
        string tenantId, string actorId, CancellationToken cancellationToken)
    {
        var previous = await Store.GetClientByTenantAsync(tenantId, cancellationToken);
        var secret = PasswordAuthenticationService.CreateOpaqueToken();
        var client = new OAuthLinkClient(
            tenantId,
            "lari-alexa-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant(),
            Hash(secret),
            previous?.RedirectUris ?? [],
            Now,
            actorId);
        await Store.SaveClientAsync(client, cancellationToken);
        foreach (var grant in await Store.ListGrantsAsync(tenantId, userId: null, cancellationToken))
        {
            await RevokeAsync(grant, actorId, "The client credentials were replaced.", cancellationToken);
        }

        await AuditAsync(tenantId, actorId, client.ClientId, SecurityAuditAction.OAuthClientChanged, "Client credentials created.", cancellationToken);
        return (client, secret);
    }

    // ----- authorization page -----

    public async ValueTask<string> SaveTransactionAsync(AuthorizeTransaction transaction, CancellationToken cancellationToken)
    {
        var id = PasswordAuthenticationService.CreateOpaqueToken();
        await Codes.SetAsync(
            new ExternalSignInCode(TransactionKey(id), transaction.TenantId, JsonSerializer.Serialize(transaction), transaction.ExpiresAt),
            cancellationToken);
        return id;
    }

    // Takes the transaction out of the store: of two posts of the same form only one goes on.
    public async ValueTask<AuthorizeTransaction?> TakeTransactionAsync(string? id, string? browserSecret, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(id) || id.Length > 128 || string.IsNullOrEmpty(browserSecret) || browserSecret.Length > 128
            || await Codes.RedeemAsync(TransactionKey(id), cancellationToken) is not { } stored
            || stored.ExpiresAt <= Now
            || JsonSerializer.Deserialize<AuthorizeTransaction>(stored.UserId) is not { } transaction)
        {
            return null;
        }

        return FixedEquals(Hash(browserSecret), transaction.BrowserHash) ? transaction : null;
    }

    // The password step. Null: refused. A null challenge in the result: the account has no second factor and cannot link.
    public async ValueTask<(bool Accepted, string? MfaChallenge)> CheckPasswordAsync(
        string tenantId, string identifier, string password, CancellationToken cancellationToken)
    {
        if (!await TenantActiveAsync(tenantId, cancellationToken)
            || await Authentication.AuthenticateAsync(tenantId, identifier, password, cancellationToken) is not { } outcome)
        {
            return (false, null);
        }

        if (outcome.Session is { } session)
        {
            // This page never keeps a console session.
            await Authentication.SignOutAsync(session.AccessToken, cancellationToken);
            return (true, null);
        }

        return (true, outcome.MfaChallengeCode);
    }

    public async ValueTask<string?> CheckSecondFactorAsync(
        string tenantId, string challenge, string code, CancellationToken cancellationToken)
    {
        if (await Authentication.VerifyMfaChallengeAsync(challenge, code, cancellationToken) is not { } result)
        {
            return null;
        }

        await Authentication.SignOutAsync(result.AccessToken, cancellationToken);
        return string.Equals(result.Profile.TenantId, tenantId, StringComparison.Ordinal) ? result.Profile.UserId : null;
    }

    // The user as verified by the second factor. The stamp is taken here, so a password or factor changed while the consent page is
    // open ends the linking.
    public async ValueTask<AuthorizeTransaction?> ConfirmUserAsync(
        AuthorizeTransaction transaction, string userId, CancellationToken cancellationToken)
        => await CredentialStampAsync(transaction.TenantId, userId, cancellationToken) is { } stamp
            ? transaction with { Stage = SignInStage.Consent, MfaChallenge = null, UserId = userId, CredentialStamp = stamp }
            : null;

    public async ValueTask<string?> IssueCodeAsync(AuthorizeTransaction transaction, CancellationToken cancellationToken)
    {
        if (transaction is not { Stage: SignInStage.Consent, UserId: { } userId }
            || await CredentialStampAsync(transaction.TenantId, userId, cancellationToken) is not { } stamp
            || stamp != transaction.CredentialStamp)
        {
            return null;
        }

        var code = PasswordAuthenticationService.CreateOpaqueToken();
        var payload = new CodePayload(
            userId, transaction.Request.ClientId, transaction.Request.RedirectUri, transaction.Request.CodeChallenge,
            transaction.Request.Scope, stamp);
        await Codes.SetAsync(
            new ExternalSignInCode(CodeKey(Hash(code)), transaction.TenantId, JsonSerializer.Serialize(payload), Now.Add(CodeLifetime)),
            cancellationToken);
        await AuditAsync(transaction.TenantId, userId, transaction.Request.ClientId, SecurityAuditAction.OAuthLinkAuthorized,
            $"Account linking approved with scope {transaction.Request.Scope}.", cancellationToken);
        return code;
    }

    public ValueTask RecordDeniedAsync(AuthorizeTransaction transaction, string reason, CancellationToken cancellationToken)
        => AuditAsync(transaction.TenantId, transaction.UserId, transaction.Request.ClientId, SecurityAuditAction.OAuthLinkRefused,
            reason, cancellationToken);

    // ----- tokens -----

    public async ValueTask<TokenResponse?> ExchangeCodeAsync(
        OAuthLinkClient client, string? code, string? redirectUri, string? codeVerifier, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(code) || code.Length > 128)
        {
            return null;
        }

        var codeHash = Hash(code);
        if (await Codes.RedeemAsync(CodeKey(codeHash), cancellationToken) is not { } stored)
        {
            // Left before looking for the grant: the first use may still be storing it, and reads this after it did.
            await Codes.SetAsync(
                new ExternalSignInCode(ReplayKey(codeHash), client.TenantId, client.ClientId, Now.Add(CodeLifetime)), cancellationToken);
            // A code sent a second time: whatever it produced is no longer trusted.
            if (await Store.FindByCodeAsync(codeHash, cancellationToken) is { } issued && issued.ClientId == client.ClientId)
            {
                await ReportReplayAsync(issued, "An authorization code was used twice.", cancellationToken);
            }

            return null;
        }

        if (stored.ExpiresAt <= Now
            || stored.TenantId != client.TenantId
            || JsonSerializer.Deserialize<CodePayload>(stored.UserId) is not { } payload
            || payload.ClientId != client.ClientId
            || !string.Equals(payload.RedirectUri, redirectUri, StringComparison.Ordinal)
            || !VerifierMatches(codeVerifier, payload.CodeChallenge)
            || await CredentialStampAsync(client.TenantId, payload.UserId, cancellationToken) is not { } stamp
            || stamp != payload.CredentialStamp)
        {
            return null;
        }

        var access = PasswordAuthenticationService.CreateOpaqueToken();
        var grantId = Guid.CreateVersion7();
        var refresh = NewRefreshToken(grantId);
        var now = Now;
        var issuedGrant = new OAuthLinkGrant(
            grantId, client.TenantId, payload.UserId, client.ClientId, payload.Scope, codeHash,
            Hash(access), now.Add(AccessLifetime), Hash(refresh), PreviousRefreshTokenHash: null, RotatedAt: null,
            now.Add(RefreshLifetime), stamp, now, LastUsedAt: null, RevokedAt: null, Version: 1);
        await Store.AddGrantAsync(issuedGrant, cancellationToken);
        if (await Codes.RedeemAsync(ReplayKey(codeHash), cancellationToken) is { } again && again.UserId == client.ClientId)
        {
            await ReportReplayAsync(issuedGrant, "An authorization code was used twice.", cancellationToken);
            return null;
        }

        await NotifyLinkedAsync(issuedGrant, cancellationToken);
        return new TokenResponse(access, (int)AccessLifetime.TotalSeconds, refresh, payload.Scope);
    }

    public async ValueTask<TokenResponse?> RefreshAsync(OAuthLinkClient client, string? refreshToken, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(refreshToken) || refreshToken.Length > 128)
        {
            return null;
        }

        var hash = Hash(refreshToken);
        if (await Store.FindByRefreshTokenAsync(hash, cancellationToken) is not { } grant)
        {
            await ReportStaleRefreshAsync(client, refreshToken, cancellationToken);
            return null;
        }

        if (grant.ClientId != client.ClientId
            || grant.TenantId != client.TenantId
            || grant.RevokedAt is not null)
        {
            return null;
        }

        var now = Now;
        if (grant.RefreshTokenHash != hash)
        {
            if (grant.RotatedAt is not { } rotated || now - rotated > RefreshRetryGrace)
            {
                await ReportReplayAsync(grant, "A replaced refresh token was used again.", cancellationToken);
            }

            return null;
        }

        if (grant.RefreshExpiresAt <= now
            || await CredentialStampAsync(grant.TenantId, grant.UserId, cancellationToken) != grant.CredentialStamp)
        {
            return null;
        }

        var access = PasswordAuthenticationService.CreateOpaqueToken();
        var next = NewRefreshToken(grant.Id);
        var rotatedGrant = grant with
        {
            AccessTokenHash = Hash(access),
            AccessExpiresAt = now.Add(AccessLifetime),
            RefreshTokenHash = Hash(next),
            PreviousRefreshTokenHash = hash,
            RotatedAt = now,
            RefreshExpiresAt = now.Add(RefreshLifetime),
            LastUsedAt = now,
            Version = grant.Version + 1
        };
        return await Store.TryReplaceGrantAsync(rotatedGrant, grant.Version, cancellationToken)
            ? new TokenResponse(access, (int)AccessLifetime.TotalSeconds, next, grant.Scope)
            : null;
    }

    // A refresh token names its device, so one replaced more than one rotation ago (no longer stored) is still recognised as a copy.
    private static string NewRefreshToken(Guid grantId) => $"{grantId:N}.{PasswordAuthenticationService.CreateOpaqueToken()}";

    private async ValueTask ReportStaleRefreshAsync(OAuthLinkClient client, string refreshToken, CancellationToken cancellationToken)
    {
        if (refreshToken.Split('.', 2) is [var id, _]
            && Guid.TryParseExact(id, "N", out var grantId)
            && await Store.GetGrantAsync(client.TenantId, grantId, cancellationToken) is { RevokedAt: null } grant
            && grant.ClientId == client.ClientId)
        {
            await ReportReplayAsync(grant, "A replaced refresh token was used again.", cancellationToken);
        }
    }

    // Revocation by the client: an unknown token or another client's token changes nothing.
    public async ValueTask RevokeTokenAsync(OAuthLinkClient client, string? token, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 128)
        {
            return;
        }

        var hash = Hash(token);
        var grant = await Store.FindByRefreshTokenAsync(hash, cancellationToken)
            ?? await Store.FindByAccessTokenAsync(hash, cancellationToken);
        if (grant is not null && grant.ClientId == client.ClientId)
        {
            await RevokeAsync(grant, grant.UserId, "Revoked by the linked service.", cancellationToken);
        }
    }

    public async ValueTask<OAuthLinkPrincipal?> ValidateAsync(
        string accessToken, string requiredScope, CancellationToken cancellationToken = default)
    {
        if (!Enabled || string.IsNullOrEmpty(accessToken) || accessToken.Length > 128)
        {
            return null;
        }

        var now = Now;
        if (await Store.FindByAccessTokenAsync(Hash(accessToken), cancellationToken) is not { } grant
            || grant.RevokedAt is not null
            || grant.AccessExpiresAt <= now
            || !grant.Scope.Split(' ').Contains(requiredScope, StringComparer.Ordinal)
            || (await Store.GetClientByTenantAsync(grant.TenantId, cancellationToken))?.ClientId != grant.ClientId
            || await CredentialStampAsync(grant.TenantId, grant.UserId, cancellationToken) != grant.CredentialStamp)
        {
            return null;
        }

        if (grant.LastUsedAt is null || now - grant.LastUsedAt > LastUsedStep)
        {
            // Lost to a concurrent rotation or revocation on purpose: the version check keeps theirs.
            await Store.TryReplaceGrantAsync(grant with { LastUsedAt = now, Version = grant.Version + 1 }, grant.Version, cancellationToken);
        }

        return new OAuthLinkPrincipal(grant.TenantId, grant.UserId, grant.Id, grant.ClientId, grant.Scope);
    }

    // ----- linked devices -----

    public async ValueTask<IReadOnlyList<OAuthLinkGrant>> ListDevicesAsync(
        string tenantId, string? userId, CancellationToken cancellationToken)
    {
        var now = Now;
        return (await Store.ListGrantsAsync(tenantId, userId, cancellationToken))
            .Where(grant => grant.RevokedAt is null && grant.RefreshExpiresAt > now)
            .ToArray();
    }

    // userId null: an administrator, any user of the tenant.
    public async ValueTask<bool> RevokeDeviceAsync(
        string tenantId, string? userId, string actorId, Guid id, CancellationToken cancellationToken)
    {
        if (await Store.GetGrantAsync(tenantId, id, cancellationToken) is not { RevokedAt: null } grant
            || (userId is not null && grant.UserId != userId))
        {
            return false;
        }

        return await RevokeAsync(grant, actorId, "Unlinked in the console.", cancellationToken);
    }

    // "Sign out everywhere" and a deactivation also end the linked devices. The new marker ends the codes not yet exchanged.
    public async ValueTask RevokeUserDevicesAsync(string tenantId, string userId, string reason, CancellationToken cancellationToken)
    {
        await Store.SetUserMarkerAsync(tenantId, userId, PasswordAuthenticationService.CreateOpaqueToken(), cancellationToken);
        foreach (var grant in await Store.ListGrantsAsync(tenantId, userId, cancellationToken))
        {
            await RevokeAsync(grant, userId, reason, cancellationToken);
        }
    }

    private async ValueTask<bool> RevokeAsync(OAuthLinkGrant grant, string actorId, string reason, CancellationToken cancellationToken)
    {
        // Retried: a refresh running at the same time must not keep the device linked.
        for (var attempt = 0; attempt < 5; attempt++)
        {
            if (grant.RevokedAt is not null)
            {
                return false;
            }

            if (await Store.TryReplaceGrantAsync(grant with { RevokedAt = Now, Version = grant.Version + 1 }, grant.Version, cancellationToken))
            {
                await AuditAsync(grant.TenantId, actorId, grant.Id.ToString(), SecurityAuditAction.OAuthLinkRevoked, reason, cancellationToken);
                return true;
            }

            if (await Store.GetGrantAsync(grant.TenantId, grant.Id, cancellationToken) is not { } current)
            {
                return false;
            }

            grant = current;
        }

        throw new InvalidOperationException("The linked device could not be revoked. Try again.");
    }

    private async ValueTask ReportReplayAsync(OAuthLinkGrant grant, string detail, CancellationToken cancellationToken)
    {
        await AuditAsync(grant.TenantId, grant.UserId, grant.Id.ToString(), SecurityAuditAction.OAuthReplayDetected, detail, cancellationToken);
        await RevokeAsync(grant, grant.UserId, detail, cancellationToken);
    }

    private async ValueTask<bool> TenantActiveAsync(string tenantId, CancellationToken cancellationToken)
        => _services.GetService<ITenantStore>() is not { } tenants
            || await tenants.GetAsync(tenantId, cancellationToken) is null or { Status: TenantStatus.Active };

    // Null when the user may not hold a link: unknown, inactive, without access or without a second factor. The value changes with the
    // password or the second factor, which ends the links made before.
    private async ValueTask<string?> CredentialStampAsync(string tenantId, string userId, CancellationToken cancellationToken)
    {
        if (!await TenantActiveAsync(tenantId, cancellationToken)
            || await _services.GetRequiredService<IUserAccessStore>().GetByIdAsync(tenantId, userId, cancellationToken)
                is not { MfaEnabled: true, Profile.IsActive: true } account
            || await _services.GetRequiredService<IEffectiveAccessResolver>().ResolveAsync(tenantId, userId, cancellationToken) is null)
        {
            return null;
        }

        var marker = await Store.GetUserMarkerAsync(tenantId, userId, cancellationToken);
        return Hash($"{account.PasswordHash}|{account.MfaSecret?.CipherText}|{marker}");
    }

    internal static bool IsCodeChallenge(string? value)
        => value is { Length: 43 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static bool VerifierMatches(string? verifier, string challenge)
    {
        if (verifier is not { Length: >= 43 and <= 128 } || !verifier.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '~'))
        {
            return false;
        }

        var computed = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return FixedEquals(computed, challenge);
    }

    // Sent aside: the linked service waits for its tokens, and a failed delivery must not undo the link.
    private async ValueTask NotifyLinkedAsync(OAuthLinkGrant grant, CancellationToken cancellationToken)
    {
        if (_services.GetService<IOAuthLinkNotifier>() is not { } notifier
            || await _services.GetRequiredService<IUserAccessStore>().GetByIdAsync(grant.TenantId, grant.UserId, cancellationToken)
                is not { Profile: var profile })
        {
            return;
        }

        var notification = new OAuthLinkNotification(grant.TenantId, grant.UserId, profile.Email, profile.DisplayName, grant.CreatedAt);
        _ = Task.Run(async () =>
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await notifier.SendAsync(notification, timeout.Token);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // Only the type: a delivery error may quote the address.
                _services.GetService<ILogger<OAuthServerService>>()?.LogError(
                    "The linked device notice for tenant {TenantId} could not be sent ({Error}).",
                    notification.TenantId, exception.GetType().Name);
            }
        }, CancellationToken.None);
    }

    private async ValueTask AuditAsync(
        string tenantId, string? userId, string identifier, SecurityAuditAction action, string detail, CancellationToken cancellationToken)
    {
        if (_services.GetService<ISecurityAuditStore>() is not { } audit)
        {
            return;
        }

        var origin = SecurityAuditOrigin.Current;
        await audit.RecordAsync(
            new SecurityAuditEntry(Guid.CreateVersion7(), tenantId, userId, identifier, action, detail, Now)
            {
                SourceIp = origin?.SourceIp,
                UserAgent = origin?.UserAgent is { } agent ? new string(agent.Where(c => !char.IsControl(c)).Take(256).ToArray()) : null
            },
            cancellationToken);
    }

    private static string TransactionKey(string id) => "oauth-transaction:" + Hash(id);

    private static string CodeKey(string codeHash) => "oauth-code:" + codeHash;

    private static string ReplayKey(string codeHash) => "oauth-code-again:" + codeHash;

    private sealed record CodePayload(
        string UserId, string ClientId, string RedirectUri, string CodeChallenge, string Scope, string CredentialStamp);
}

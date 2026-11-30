using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Integrations.Domain;
using Lari.AI.Core.Integrations.OAuth;
using Lari.AI.Core.Integrations.Ports;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Core.Shared.Concurrency;

namespace Lari.AI.Runtime.Integrations.Mcp.OAuth;

/// <summary>The connection state of one MCP server as the admin API and screen show it. It never carries a token.</summary>
public sealed record McpOAuthStatusView(
    Guid ServerId,
    string ServerName,
    McpOAuthConnectionStatus Status,
    string? IssuerHost,
    IReadOnlyList<string> Scopes,
    DateTimeOffset? ConnectedAt,
    string? ConnectedBy,
    DateTimeOffset? AccessTokenExpiresAt,
    DateTimeOffset? LastRefreshAt,
    bool HasRefreshToken,
    string? Registration,
    string? LastError,
    IReadOnlyList<string> RequiredScopes);

/// <summary>What the review step shows before the browser is sent to the authorization server.</summary>
public sealed record McpOAuthPreviewResult(
    string ServerName,
    string ServerUrl,
    string Issuer,
    string IssuerHost,
    string AuthorizationHost,
    IReadOnlyList<string> Scopes,
    string Registration,
    string RedirectUri,
    bool RefreshExpected);

/// <summary>The authorization address the browser is sent to, and when the attempt expires.</summary>
public sealed record McpOAuthAuthorizationResult(string AuthorizationUrl, Guid AttemptId, DateTimeOffset ExpiresAt);

/// <summary>What the callback page posts: a code and a state, or an error and a state.</summary>
public sealed record McpOAuthCallbackRequest(string? Code, string? State, string? Iss, string? Error, string? ErrorDescription);

/// <summary>
/// The sign-in flow an administrator runs from the MCP servers screen: preview (discovery, nothing leaves the host but the
/// metadata requests), authorize (registers the client when needed, creates the single-use attempt and returns the address of the
/// authorization server), complete (the callback: consumes the attempt, checks the state, the user and <c>iss</c>, exchanges the
/// code), and disconnect (best effort RFC 7009 revocation, then local deletion whatever the outcome).
/// </summary>
public sealed partial class McpOAuthFlowService
{
    private static readonly TimeSpan RegistrationSpacing = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan RevokeTimeout = TimeSpan.FromSeconds(10);

    [GeneratedRegex("^[A-Za-z0-9_.-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex ErrorCodePattern();

    private readonly McpRemoteClientFactory _remote;
    private readonly McpOAuthDiscoveryService _discovery;
    private readonly McpOAuthHttpClient _http;
    private readonly McpOAuthTokenClient _tokenClient;
    private readonly IMcpOAuthStore _store;
    private readonly IIntegrationCatalogStore _catalog;
    private readonly IntegrationSecrets _secrets;
    private readonly ISecretEncryptionService? _encryption;
    private readonly McpOAuthAuditor _auditor;
    private readonly IDistributedLockService? _locks;
    private readonly McpSessionPool? _pool;
    private readonly ITenantStore? _tenants;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastRegistration = new(StringComparer.Ordinal);

    /// <summary>
    /// Creates the service from the discovery, token, store, secret and audit services it coordinates.
    /// </summary>
    public McpOAuthFlowService(
        McpRemoteClientFactory remote,
        McpOAuthDiscoveryService discovery,
        McpOAuthHttpClient http,
        McpOAuthTokenClient tokenClient,
        McpOAuthTokenService tokens,
        IMcpOAuthStore store,
        IIntegrationCatalogStore catalog,
        IntegrationSecrets secrets,
        McpOAuthAuditor auditor,
        ISecretEncryptionService? encryption = null,
        IDistributedLockService? locks = null,
        McpSessionPool? pool = null,
        ITenantStore? tenants = null,
        TimeProvider? clock = null)
    {
        _remote = remote;
        _discovery = discovery;
        _http = http;
        _tokenClient = tokenClient;
        _store = store;
        _catalog = catalog;
        _secrets = secrets;
        _auditor = auditor;
        _encryption = encryption;
        _locks = locks;
        _pool = pool;
        _tenants = tenants;
        _clock = clock ?? TimeProvider.System;
    }

    private McpOAuthOptions Options => _remote.Policy.Options.OAuth;

    /// <summary>True when the operator turned the OAuth sign-in on; every route answers <c>404</c> otherwise.</summary>
    public bool Enabled => Options.Enabled;

    // ---- status ----------------------------------------------------------------------------------------------------

    /// <summary>
    /// Builds the status view of an MCP server from its OAuth connection; <c>null</c> connection means not connected.
    /// </summary>
    public static McpOAuthStatusView ToView(McpServerRecord server, McpOAuthConnection? connection)
        => new(
            server.Id,
            server.Name,
            connection?.Status ?? McpOAuthConnectionStatus.NotConnected,
            McpOAuthTokenService.IssuerHost(connection?.Issuer),
            connection?.GrantedScopes ?? [],
            connection?.ConnectedAt,
            connection?.ConnectedBy,
            connection?.AccessTokenExpiresAt,
            connection?.LastRefreshAt,
            connection?.HasRefreshToken ?? false,
            connection?.Registration switch
            {
                McpOAuthClientRegistration.PreRegistered => "preRegistered",
                McpOAuthClientRegistration.Dynamic => "dynamic",
                _ => server.OAuth is { ClientId.Length: > 0 } ? "preRegistered" : null
            },
            connection?.LastError,
            connection?.RequiredScopes ?? []);

    /// <summary>
    /// Returns the OAuth status of the server. Throws when OAuth is not enabled or the server does not exist.
    /// </summary>
    public async Task<McpOAuthStatusView> GetStatusAsync(string tenantId, Guid serverId, CancellationToken cancellationToken)
    {
        EnsureEnabled();
        var server = await RequireServerAsync(tenantId, serverId, cancellationToken).ConfigureAwait(false);
        return ToView(server, await _store.GetConnectionAsync(tenantId, serverId, McpOAuthTokenService.SubjectFor(tenantId), cancellationToken).ConfigureAwait(false));
    }

    /// <summary>The status of every OAuth server of the tenant, by server id (for the list screen and the system status).</summary>
    public async Task<IReadOnlyDictionary<Guid, McpOAuthStatusView>> ListStatusesAsync(
        string tenantId, IEnumerable<McpServerRecord> servers, CancellationToken cancellationToken)
    {
        var connections = (await _store.ListConnectionsAsync(tenantId, cancellationToken).ConfigureAwait(false))
            .Where(connection => connection.Subject == McpOAuthTokenService.SubjectFor(tenantId))
            .ToDictionary(connection => connection.ServerId);
        return servers
            .Where(server => server.OAuth is not null)
            .ToDictionary(server => server.Id, server => ToView(server, connections.GetValueOrDefault(server.Id)));
    }

    // ---- preview and authorize -------------------------------------------------------------------------------------

    /// <summary>
    /// Discovers the authorization server of the MCP server and returns what an authorization would use, without starting it.
    /// </summary>
    public async Task<McpOAuthPreviewResult> PreviewAsync(string tenantId, Guid serverId, string? scopes, CancellationToken cancellationToken)
    {
        var (server, discovery) = await PrepareAsync(tenantId, serverId, scopes, cancellationToken).ConfigureAwait(false);
        var client = await ResolveClientAsync(tenantId, server, discovery, register: false, cancellationToken).ConfigureAwait(false);
        return new McpOAuthPreviewResult(
            server.Name,
            McpOAuthUris.Canonical(new Uri(server.Url!)),
            discovery.Issuer,
            discovery.IssuerHost,
            discovery.AuthorizationHost,
            discovery.Scopes,
            client.Registration == McpOAuthClientRegistration.Dynamic ? "dynamic" : "preRegistered",
            Options.CallbackUri!.AbsoluteUri,
            discovery.RefreshExpected);
    }

    /// <summary>
    /// Starts an authorization of the server for the user and returns the address to open. Throws when secret encryption is not available.
    /// </summary>
    public async Task<McpOAuthAuthorizationResult> AuthorizeAsync(
        string tenantId, string userId, Guid serverId, string? scopes, CancellationToken cancellationToken)
    {
        if (_encryption is null || !_secrets.IsAvailable)
        {
            throw new McpOAuthException("OAuth sign-in needs the secret store, which is not configured on this host.");
        }

        await using var connectLock = await AcquireConnectLockAsync(tenantId, serverId, cancellationToken).ConfigureAwait(false);
        var (server, discovery) = await PrepareAsync(tenantId, serverId, scopes, cancellationToken).ConfigureAwait(false);
        var client = await ResolveClientAsync(tenantId, server, discovery, register: true, cancellationToken, userId).ConfigureAwait(false);

        var now = _clock.GetUtcNow();
        var state = RandomToken(32);
        var verifier = RandomToken(64);
        var (cipher, iv) = _encryption.Encrypt(verifier);
        var attempt = new McpOAuthAttempt(
            HashState(state),
            tenantId,
            server.Id,
            userId,
            cipher,
            iv,
            Options.CallbackUri!.AbsoluteUri,
            discovery.Issuer,
            discovery.TokenEndpoint,
            discovery.ResourceUri,
            client.ClientId!,
            client.Registration,
            now,
            now.AddMinutes(Options.AttemptLifetimeMinutes))
        {
            AttemptId = Guid.NewGuid(),
            RevocationEndpoint = discovery.RevocationEndpoint,
            ClientSecretKey = client.ClientSecretKey,
            TokenAuthMethod = client.TokenAuthMethod,
            Scopes = discovery.Scopes,
            IssuerParameterRequired = discovery.IssuerParameterSupported,
            RefreshExpected = discovery.RefreshExpected
        };
        await _store.DeleteExpiredAttemptsAsync(now, cancellationToken).ConfigureAwait(false);
        await _store.SaveAttemptAsync(attempt, cancellationToken).ConfigureAwait(false);
        await _auditor.RecordAsync(
            SecurityAuditAction.McpOAuthAuthorizationStarted, tenantId, userId, server.Id, server.Name, discovery.IssuerHost, discovery.Scopes).ConfigureAwait(false);

        var url = BuildAuthorizationUrl(
            discovery.AuthorizationEndpoint,
            [
                ("response_type", "code"),
                ("client_id", client.ClientId!),
                ("redirect_uri", attempt.RedirectUri),
                ("state", state),
                ("code_challenge", Challenge(verifier)),
                ("code_challenge_method", "S256"),
                .. discovery.Scopes.Count > 0 ? [("scope", string.Join(' ', discovery.Scopes))] : Array.Empty<(string, string)>(),
                ("resource", discovery.ResourceUri)
            ]);
        return new McpOAuthAuthorizationResult(url, attempt.AttemptId, attempt.ExpiresAt);
    }

    // ---- callback ----------------------------------------------------------------------------------------------------

    /// <summary>
    /// Completes the flow for the administrator who started it. The attempt is consumed (single use) before anything else is
    /// checked, so a replayed or foreign callback cannot be tried again. Every failure throws <see cref="McpOAuthException"/>
    /// with a message free of the code, the state and any secret.
    /// </summary>
    public async Task<McpOAuthStatusView> CompleteAsync(
        string tenantId, string userId, McpOAuthCallbackRequest request, Guid? expectedServerId, CancellationToken cancellationToken)
    {
        EnsureEnabled();
        // The route of a server answers 404 for a server that does not exist, like every other route of that server.
        if (expectedServerId is { } routeServerId
            && await _catalog.GetMcpServerAsync(routeServerId, tenantId, cancellationToken).ConfigureAwait(false) is null)
        {
            throw new KeyNotFoundException("MCP server not found.");
        }

        if (string.IsNullOrWhiteSpace(request.State) || request.State.Length > 512)
        {
            throw new McpOAuthException("The sign-in response carries no state. Start the connection again.");
        }

        var stateHash = HashState(request.State);
        var attempt = await _store.TakeAttemptAsync(tenantId, stateHash, cancellationToken).ConfigureAwait(false)
            ?? throw new McpOAuthException(
                "The sign-in attempt was not found. It was already used, replaced by a newer one or has expired. Start the connection again.");
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(attempt.StateHash), Encoding.ASCII.GetBytes(stateHash)))
        {
            throw new McpOAuthException("The sign-in response does not match the attempt. Start the connection again.");
        }

        var server = await _catalog.GetMcpServerAsync(attempt.ServerId, tenantId, cancellationToken).ConfigureAwait(false);
        if (server is null || server.OAuth is null || (expectedServerId is { } expected && expected != attempt.ServerId))
        {
            throw new McpOAuthException("The MCP server of this sign-in no longer exists or no longer uses OAuth.");
        }

        var issuerHost = McpOAuthTokenService.IssuerHost(attempt.Issuer);
        if (!string.Equals(attempt.UserId, userId, StringComparison.Ordinal))
        {
            await FailAsync(tenantId, userId, server, attempt, "The sign-in was completed by a different user than the one who started it.", issuerHost, cancellationToken).ConfigureAwait(false);
            throw new McpOAuthException("The sign-in must be completed by the administrator who started it. Start the connection again.");
        }

        if (attempt.ExpiresAt <= _clock.GetUtcNow())
        {
            await FailAsync(tenantId, userId, server, attempt, "The sign-in attempt expired.", issuerHost, cancellationToken).ConfigureAwait(false);
            throw new McpOAuthException("The sign-in attempt expired. Start the connection again.");
        }

        if (!string.IsNullOrEmpty(request.Error))
        {
            var code = ErrorCodePattern().IsMatch(request.Error) ? request.Error : "error";
            await FailAsync(tenantId, userId, server, attempt, $"The authorization server returned an error ({code}).", issuerHost, cancellationToken).ConfigureAwait(false);
            throw new McpOAuthException(code == "access_denied"
                ? "The authorization server denied the request (access_denied)."
                : $"The authorization server returned an error ({code}).");
        }

        if (string.IsNullOrWhiteSpace(request.Code) || request.Code.Length > 4096)
        {
            await FailAsync(tenantId, userId, server, attempt, "The sign-in response carried no code.", issuerHost, cancellationToken).ConfigureAwait(false);
            throw new McpOAuthException("The authorization server returned no code.");
        }

        // RFC 9207: the issuer of the response must be the one the attempt was started with (a mix-up attack answers from another one).
        if ((attempt.IssuerParameterRequired || !string.IsNullOrEmpty(request.Iss))
            && !string.Equals(request.Iss, attempt.Issuer, StringComparison.Ordinal))
        {
            await FailAsync(tenantId, userId, server, attempt, "The sign-in response came from a different issuer.", issuerHost, cancellationToken).ConfigureAwait(false);
            throw new McpOAuthException("The sign-in response did not come from the authorization server it was started with.");
        }

        string verifier;
        string? clientSecret = null;
        try
        {
            verifier = _encryption!.Decrypt(attempt.EncryptedVerifier, attempt.VerifierIv);
            if (!string.IsNullOrEmpty(attempt.ClientSecretKey))
            {
                clientSecret = await _secrets.ResolveAsync(tenantId, attempt.ClientSecretKey, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or CryptographicException or NullReferenceException)
        {
            await FailAsync(tenantId, userId, server, attempt, "The sign-in data could not be read.", issuerHost, cancellationToken).ConfigureAwait(false);
            throw new McpOAuthException("The sign-in data could not be read. Start the connection again.");
        }

        McpOAuthTokenResponse response;
        try
        {
            response = await _tokenClient.ExchangeCodeAsync(
                attempt.TokenEndpoint,
                attempt.ClientId,
                clientSecret,
                attempt.TokenAuthMethod,
                request.Code,
                verifier,
                attempt.RedirectUri,
                attempt.ResourceUri,
                cancellationToken).ConfigureAwait(false);
        }
        catch (McpOAuthException exception)
        {
            var reason = exception is McpOAuthTokenException token ? $"The code exchange was refused ({token.Code})." : "The code exchange failed.";
            await FailAsync(tenantId, userId, server, attempt, reason, issuerHost, cancellationToken).ConfigureAwait(false);
            throw new McpOAuthException(exception.Message);
        }

        var now = _clock.GetUtcNow();
        var subject = McpOAuthTokenService.SubjectFor(tenantId);
        var tokenKey = McpOAuthSecretKeys.Token(server.Id, subject);
        var tokens = new McpOAuthTokenSet(
            response.AccessToken,
            response.RefreshToken,
            response.ExpiresInSeconds is { } seconds ? now.AddSeconds(seconds) : null,
            "Bearer",
            0);
        await _secrets.StoreOAuthAsync(tenantId, tokenKey, tokens, cancellationToken).ConfigureAwait(false);
        var granted = response.Scope is { } scopeText ? McpOAuthUris.SplitScopes(scopeText) : attempt.Scopes;
        var existing = await _store.GetConnectionAsync(tenantId, server.Id, subject, cancellationToken).ConfigureAwait(false);
        var connection = new McpOAuthConnection(tenantId, server.Id, subject, Guid.NewGuid(), McpOAuthConnectionStatus.Connected, now)
        {
            Issuer = attempt.Issuer,
            ResourceUri = attempt.ResourceUri,
            TokenEndpoint = attempt.TokenEndpoint,
            RevocationEndpoint = attempt.RevocationEndpoint,
            ClientId = attempt.ClientId,
            Registration = attempt.Registration,
            ClientSecretKey = attempt.ClientSecretKey,
            TokenAuthMethod = attempt.TokenAuthMethod,
            RegisteredRedirectUri = existing?.RegisteredRedirectUri,
            GrantedScopes = granted,
            HasRefreshToken = !string.IsNullOrEmpty(tokens.RefreshToken),
            AccessTokenExpiresAt = tokens.ExpiresAt,
            ConnectedAt = now,
            ConnectedBy = userId,
            TokenSecretKey = tokenKey
        };
        await _store.UpsertConnectionAsync(connection, cancellationToken).ConfigureAwait(false);
        await InvalidatePoolAsync(tenantId, server.Id).ConfigureAwait(false);
        await _auditor.RecordAsync(SecurityAuditAction.McpOAuthConnected, tenantId, userId, server.Id, server.Name, issuerHost, granted).ConfigureAwait(false);
        return ToView(server, connection);
    }

    // ---- disconnect and lifecycle -------------------------------------------------------------------------------------

    /// <summary>Disconnects an administrator-initiated connection: best effort revocation, then the token and the connection are deleted.</summary>
    public async Task<McpOAuthStatusView> DisconnectAsync(string tenantId, string userId, Guid serverId, CancellationToken cancellationToken)
    {
        EnsureEnabled();
        var server = await RequireServerAsync(tenantId, serverId, cancellationToken).ConfigureAwait(false);
        var remaining = await DisconnectCoreAsync(tenantId, userId, server, keepPublicRegistration: true, cancellationToken).ConfigureAwait(false);
        return ToView(server, remaining);
    }

    /// <summary>
    /// The server was deleted, or its URL, transport or authentication changed: the same cleanup as a disconnect, with nothing
    /// kept (a token is bound to the resource it was issued for).
    /// </summary>
    public async Task CleanupServerAsync(string tenantId, string? userId, McpServerRecord server, CancellationToken cancellationToken)
    {
        await DisconnectCoreAsync(tenantId, userId, server, keepPublicRegistration: false, cancellationToken).ConfigureAwait(false);
        await _store.DeleteForServerAsync(tenantId, server.Id, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The tenant was deleted: every OAuth connection of its MCP servers is revoked (best effort) and deleted.</summary>
    public async Task CleanupTenantAsync(string tenantId, string? userId, CancellationToken cancellationToken)
    {
        foreach (var server in await _catalog.ListMcpServersAsync(tenantId, cancellationToken).ConfigureAwait(false))
        {
            if (server.OAuth is not null)
            {
                await CleanupServerAsync(tenantId, userId, server, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<McpOAuthConnection?> DisconnectCoreAsync(
        string tenantId, string? userId, McpServerRecord server, bool keepPublicRegistration, CancellationToken cancellationToken)
    {
        var subject = McpOAuthTokenService.SubjectFor(tenantId);
        var connection = await _store.GetConnectionAsync(tenantId, server.Id, subject, cancellationToken).ConfigureAwait(false);
        if (connection is null)
        {
            await _store.DeleteForServerAsync(tenantId, server.Id, cancellationToken).ConfigureAwait(false);
            return null;
        }

        if (!string.IsNullOrEmpty(connection.TokenSecretKey))
        {
            await TryRevokeAsync(tenantId, connection, cancellationToken).ConfigureAwait(false);
            await _secrets.DeleteAsync(tenantId, connection.TokenSecretKey, CancellationToken.None).ConfigureAwait(false);
        }

        McpOAuthConnection? kept = null;
        var dynamicWithSecret = connection.Registration == McpOAuthClientRegistration.Dynamic && !string.IsNullOrEmpty(connection.ClientSecretKey);
        if (dynamicWithSecret)
        {
            await _secrets.DeleteAsync(tenantId, connection.ClientSecretKey!, CancellationToken.None).ConfigureAwait(false);
        }

        if (keepPublicRegistration && connection.Registration == McpOAuthClientRegistration.Dynamic && !dynamicWithSecret)
        {
            // A dynamically registered public client is kept for the next connection (it is not deregistered).
            kept = new McpOAuthConnection(tenantId, server.Id, subject, Guid.NewGuid(), McpOAuthConnectionStatus.NotConnected, _clock.GetUtcNow())
            {
                Issuer = connection.Issuer,
                ClientId = connection.ClientId,
                Registration = connection.Registration,
                TokenAuthMethod = connection.TokenAuthMethod,
                RegisteredRedirectUri = connection.RegisteredRedirectUri
            };
            await _store.UpsertConnectionAsync(kept, CancellationToken.None).ConfigureAwait(false);
        }
        else
        {
            await _store.DeleteConnectionAsync(tenantId, server.Id, subject, CancellationToken.None).ConfigureAwait(false);
        }

        await InvalidatePoolAsync(tenantId, server.Id).ConfigureAwait(false);
        await _auditor.RecordAsync(
            SecurityAuditAction.McpOAuthDisconnected,
            tenantId,
            userId,
            server.Id,
            server.Name,
            McpOAuthTokenService.IssuerHost(connection.Issuer),
            connection.GrantedScopes).ConfigureAwait(false);
        return kept;
    }

    // Best effort: the refresh token first, then the access token; a failure never blocks the local deletion.
    private async Task TryRevokeAsync(string tenantId, McpOAuthConnection connection, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(connection.RevocationEndpoint) || string.IsNullOrEmpty(connection.ClientId))
        {
            return;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RevokeTimeout);
        try
        {
            var tokens = await _secrets.ResolveOAuthAsync(tenantId, connection.TokenSecretKey!, timeout.Token).ConfigureAwait(false);
            string? clientSecret = null;
            if (!string.IsNullOrEmpty(connection.ClientSecretKey))
            {
                clientSecret = await _secrets.ResolveAsync(tenantId, connection.ClientSecretKey, timeout.Token).ConfigureAwait(false);
            }

            if (!string.IsNullOrEmpty(tokens.RefreshToken))
            {
                await _tokenClient.TryRevokeAsync(
                    connection.RevocationEndpoint, connection.ClientId, clientSecret, connection.TokenAuthMethod, tokens.RefreshToken, "refresh_token", timeout.Token).ConfigureAwait(false);
            }

            await _tokenClient.TryRevokeAsync(
                connection.RevocationEndpoint, connection.ClientId, clientSecret, connection.TokenAuthMethod, tokens.AccessToken, "access_token", timeout.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidOperationException or OperationCanceledException or McpOAuthException)
        {
            // Revocation is best effort.
        }
    }

    // ---- helpers -----------------------------------------------------------------------------------------------------

    private void EnsureEnabled()
    {
        if (!Options.Enabled)
        {
            throw new McpOAuthDisabledException();
        }
    }

    private async Task<McpServerRecord> RequireServerAsync(string tenantId, Guid serverId, CancellationToken cancellationToken)
    {
        var server = await _catalog.GetMcpServerAsync(serverId, tenantId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException("MCP server not found.");
        if (!McpTransports.IsRemote(server.Transport) || server.OAuth is null)
        {
            throw new McpOAuthException("This MCP server is not configured for OAuth sign-in. Choose OAuth sign-in in its authentication and save it first.");
        }

        return server;
    }

    private async Task<(McpServerRecord Server, McpOAuthDiscovery Discovery)> PrepareAsync(
        string tenantId, Guid serverId, string? scopes, CancellationToken cancellationToken)
    {
        EnsureEnabled();
        if (Options.CallbackUri is null)
        {
            throw new McpOAuthException(
                $"The host has no usable {McpOAuthOptions.ConfigurationSection}:PublicBaseUrl (an https address of the web console, or http for localhost).");
        }

        var server = await RequireServerAsync(tenantId, serverId, cancellationToken).ConfigureAwait(false);
        var discovery = await _discovery.DiscoverAsync(server, string.IsNullOrWhiteSpace(scopes) ? server.OAuth!.Scopes : scopes, cancellationToken).ConfigureAwait(false);
        return (server, discovery);
    }

    private sealed record ResolvedClient(string? ClientId, string? ClientSecretKey, McpOAuthClientRegistration Registration, string TokenAuthMethod);

    private async Task<ResolvedClient> ResolveClientAsync(
        string tenantId,
        McpServerRecord server,
        McpOAuthDiscovery discovery,
        bool register,
        CancellationToken cancellationToken,
        string? userId = null)
    {
        var settings = server.OAuth!;
        if (!string.IsNullOrWhiteSpace(settings.ClientId))
        {
            var secretKey = string.IsNullOrWhiteSpace(settings.ClientSecretKey) ? null : settings.ClientSecretKey.Trim();
            return new ResolvedClient(settings.ClientId.Trim(), secretKey, McpOAuthClientRegistration.PreRegistered, secretKey is null ? "none" : discovery.TokenAuthMethodForSecret);
        }

        var callback = Options.CallbackUri!.AbsoluteUri;
        var subject = McpOAuthTokenService.SubjectFor(tenantId);
        var existing = await _store.GetConnectionAsync(tenantId, server.Id, subject, cancellationToken).ConfigureAwait(false);
        if (existing is { Registration: McpOAuthClientRegistration.Dynamic, ClientId.Length: > 0 }
            && string.Equals(existing.Issuer, discovery.Issuer, StringComparison.Ordinal)
            && string.Equals(existing.RegisteredRedirectUri, callback, StringComparison.Ordinal))
        {
            return new ResolvedClient(existing.ClientId, existing.ClientSecretKey, McpOAuthClientRegistration.Dynamic, existing.TokenAuthMethod);
        }

        if (!Options.AllowDynamicRegistration)
        {
            throw new McpOAuthException(
                $"MCP server '{server.Name}' has no registered client. Enter the client id of a client registered with the authorization server, "
                + $"or ask the host operator to allow dynamic registration ({McpOAuthOptions.ConfigurationSection}:AllowDynamicRegistration).");
        }

        if (string.IsNullOrEmpty(discovery.RegistrationEndpoint))
        {
            throw new McpOAuthException(
                $"The authorization server of MCP server '{server.Name}' offers no client registration. Enter the client id of a client registered with it.");
        }

        if (!register)
        {
            return new ResolvedClient(null, null, McpOAuthClientRegistration.Dynamic, "none");
        }

        var rateKey = $"{tenantId}:{server.Id:N}";
        var now = _clock.GetUtcNow();
        if (_lastRegistration.TryGetValue(rateKey, out var last) && now - last < RegistrationSpacing)
        {
            throw new McpOAuthException("A client was registered for this server a moment ago. Wait a minute before trying again.");
        }

        _lastRegistration[rateKey] = now;
        var registered = await RegisterClientAsync(tenantId, userId, server, discovery, callback, cancellationToken).ConfigureAwait(false);
        await _store.UpsertConnectionAsync(
            (existing ?? new McpOAuthConnection(tenantId, server.Id, subject, Guid.NewGuid(), McpOAuthConnectionStatus.NotConnected, now)) with
            {
                Issuer = discovery.Issuer,
                ClientId = registered.ClientId,
                Registration = McpOAuthClientRegistration.Dynamic,
                ClientSecretKey = registered.ClientSecretKey,
                TokenAuthMethod = registered.TokenAuthMethod,
                RegisteredRedirectUri = callback,
                UpdatedAt = now
            },
            cancellationToken).ConfigureAwait(false);
        return registered;
    }

    private async Task<ResolvedClient> RegisterClientAsync(
        string tenantId, string? userId, McpServerRecord server, McpOAuthDiscovery discovery, string callback, CancellationToken cancellationToken)
    {
        Uri endpoint;
        try
        {
            endpoint = _http.Policy.ValidateEndpoint(discovery.RegistrationEndpoint);
        }
        catch (McpEndpointRejectedException exception)
        {
            throw new McpOAuthException("The registration endpoint was refused: " + exception.Message);
        }

        var body = new JsonObject
        {
            ["client_name"] = "Lari.AI (" + await TenantNameAsync(tenantId, cancellationToken).ConfigureAwait(false) + ")",
            ["redirect_uris"] = new JsonArray(callback),
            ["grant_types"] = new JsonArray("authorization_code", "refresh_token"),
            ["response_types"] = new JsonArray("code"),
            ["token_endpoint_auth_method"] = "none"
        };
        var response = await _http.PostJsonAsync(endpoint, body, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccess || response.Json is null)
        {
            var error = response.Json?["error"] is JsonValue value && value.TryGetValue<string>(out var text) && ErrorCodePattern().IsMatch(text) ? $" ({text})" : string.Empty;
            throw new McpOAuthException($"The authorization server refused the client registration{error} (HTTP {response.Status}). Enter the client id of a client registered with it.");
        }

        var clientId = response.Json["client_id"] is JsonValue id && id.TryGetValue<string>(out var idText) && !string.IsNullOrWhiteSpace(idText) && idText.Length <= 512
            ? idText.Trim()
            : throw new McpOAuthException("The authorization server answered the registration without a client id.");
        string? secretKey = null;
        var method = "none";
        if (response.Json["client_secret"] is JsonValue secret && secret.TryGetValue<string>(out var secretText) && !string.IsNullOrEmpty(secretText))
        {
            secretKey = McpOAuthSecretKeys.Client(server.Id);
            await _secrets.StoreAsync(tenantId, secretKey, secretText, cancellationToken).ConfigureAwait(false);
            method = response.Json["token_endpoint_auth_method"] is JsonValue m && m.TryGetValue<string>(out var methodText)
                && methodText is "client_secret_post" or "client_secret_basic"
                    ? methodText
                    : discovery.TokenAuthMethodForSecret;
        }

        await _auditor.RecordAsync(
            SecurityAuditAction.McpOAuthClientRegistered, tenantId, userId, server.Id, server.Name, discovery.IssuerHost, null, "dynamic").ConfigureAwait(false);
        return new ResolvedClient(clientId, secretKey, McpOAuthClientRegistration.Dynamic, method);
    }

    private async Task<string> TenantNameAsync(string tenantId, CancellationToken cancellationToken)
    {
        string name = tenantId;
        try
        {
            if (_tenants is not null && await _tenants.GetAsync(tenantId, cancellationToken).ConfigureAwait(false) is { } tenant
                && !string.IsNullOrWhiteSpace(tenant.DisplayName))
            {
                name = tenant.DisplayName;
            }
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            // The tenant identifier is a fine name.
        }

        var clean = new string(name.Where(character => !char.IsControl(character)).ToArray()).Trim();
        return clean.Length > 80 ? clean[..80] : clean;
    }

    private async Task FailAsync(
        string tenantId, string userId, McpServerRecord server, McpOAuthAttempt attempt, string reason, string? issuerHost, CancellationToken cancellationToken)
    {
        var subject = McpOAuthTokenService.SubjectFor(tenantId);
        var existing = await _store.GetConnectionAsync(tenantId, server.Id, subject, cancellationToken).ConfigureAwait(false);
        // A failed reconnect does not take a working connection down.
        if (existing is null || existing.Status != McpOAuthConnectionStatus.Connected)
        {
            await _store.UpsertConnectionAsync(
                (existing ?? new McpOAuthConnection(tenantId, server.Id, subject, Guid.NewGuid(), McpOAuthConnectionStatus.Failed, _clock.GetUtcNow())) with
                {
                    Status = McpOAuthConnectionStatus.Failed,
                    LastError = reason,
                    UpdatedAt = _clock.GetUtcNow()
                },
                CancellationToken.None).ConfigureAwait(false);
        }

        await _auditor.RecordAsync(
            SecurityAuditAction.McpOAuthAuthorizationFailed, tenantId, userId, server.Id, server.Name, issuerHost, attempt.Scopes, reason).ConfigureAwait(false);
    }

    private async ValueTask InvalidatePoolAsync(string tenantId, Guid serverId)
    {
        if (_pool is not null)
        {
            await _pool.InvalidateServerAsync(tenantId, serverId).ConfigureAwait(false);
        }
    }

    private async Task<IAsyncDisposable> AcquireConnectLockAsync(string tenantId, Guid serverId, CancellationToken cancellationToken)
    {
        if (_locks is null)
        {
            return NoLock.Instance;
        }

        var handle = await _locks.AcquireLockAsync($"mcp-oauth-connect:{tenantId}:{serverId:N}", TimeSpan.FromSeconds(60), cancellationToken).ConfigureAwait(false)
            ?? throw new McpOAuthException("Another administrator is starting this connection right now. Try again in a moment.");
        return handle;
    }

    private sealed class NoLock : IAsyncDisposable
    {
        public static readonly NoLock Instance = new();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static string RandomToken(int bytes) => Base64Url(RandomNumberGenerator.GetBytes(bytes));

    private static string Base64Url(byte[] data)
        => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string Challenge(string verifier) => Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    private static string HashState(string state) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(state)));

    private static string BuildAuthorizationUrl(string endpoint, (string Name, string Value)[] parameters)
    {
        var builder = new StringBuilder(endpoint).Append(endpoint.Contains('?') ? '&' : '?');
        builder.AppendJoin('&', parameters.Select(pair => Uri.EscapeDataString(pair.Name) + "=" + Uri.EscapeDataString(pair.Value)));
        return builder.ToString();
    }
}

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Lari.AI.Core.Integrations.Domain;

namespace Lari.AI.Runtime.Integrations.Mcp.OAuth;

/// <summary>What discovery found: the endpoints, the scopes to ask for and what the server supports.</summary>
public sealed record McpOAuthDiscovery(
    string ResourceUri,
    string Issuer,
    string AuthorizationEndpoint,
    string TokenEndpoint,
    string? RegistrationEndpoint,
    string? RevocationEndpoint,
    IReadOnlyList<string> Scopes,
    bool RefreshExpected,
    bool IssuerParameterSupported,
    string TokenAuthMethodForSecret,
    bool ClientMetadataDocumentSupported = false)
{
    /// <summary>Host of the issuer.</summary>
    public string IssuerHost => new Uri(Issuer).Host;

    /// <summary>Host of the authorization endpoint.</summary>
    public string AuthorizationHost => new Uri(AuthorizationEndpoint).Host;
}

/// <summary>URL helpers of the OAuth flow.</summary>
public static class McpOAuthUris
{
    /// <summary>
    /// The canonical URI of a resource (RFC 8707): lower case scheme and host, the port only when it is not the default, no
    /// fragment, no query, no trailing slash.
    /// </summary>
    public static string Canonical(Uri uri)
    {
        var builder = new StringBuilder()
            .Append(uri.Scheme.ToLowerInvariant()).Append("://").Append(uri.IdnHost.ToLowerInvariant());
        if (!uri.IsDefaultPort)
        {
            builder.Append(':').Append(uri.Port);
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        return builder.Append(path).ToString();
    }

    /// <summary>
    /// Splits a scope list separated by spaces, tabs, line breaks or commas; empty for blank text.
    /// </summary>
    public static IReadOnlyList<string> SplitScopes(string? text)
        => string.IsNullOrWhiteSpace(text)
            ? []
            : text.Split([' ', '\t', '\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.Ordinal).ToArray();

    /// <summary>The scheme, host and port of the address.</summary>
    public static string Origin(Uri uri) => uri.GetLeftPart(UriPartial.Authority);

    /// <summary>Whether both addresses have the same scheme, host and port.</summary>
    public static bool SameOrigin(Uri left, Uri right)
        => string.Equals(left.Scheme, right.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(left.IdnHost, right.IdnHost, StringComparison.OrdinalIgnoreCase)
            && left.Port == right.Port;
}

/// <summary>
/// Finds out how to sign in to an MCP server: the unauthenticated <c>initialize</c> that answers <c>401</c>, the
/// <c>WWW-Authenticate</c> challenge, the protected resource metadata (RFC 9728) and the authorization server metadata
/// (RFC 8414 with the OpenID Connect fallback). Every address passes a host policy before it is requested, and every refusal
/// names the host and the setting that governs it.
/// </summary>
public sealed class McpOAuthDiscoveryService : IDisposable
{
    private static readonly TimeSpan MaxCache = TimeSpan.FromMinutes(10);
    private const int MaxCacheEntries = 512;

    private readonly McpRemoteClientFactory _remote;
    private readonly McpOAuthHttpClient _authHttp;
    private readonly McpOAuthHttpClient _originHttp;
    private readonly TimeProvider _clock;
    private readonly ExpiringCache<JsonObject> _cache = new(MaxCacheEntries);

    /// <summary>Creates the service from the remote client factory and the OAuth HTTP client.</summary>
    public McpOAuthDiscoveryService(McpRemoteClientFactory remote, McpOAuthHttpClient authHttp, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(remote);
        ArgumentNullException.ThrowIfNull(authHttp);
        _remote = remote;
        _authHttp = authHttp;
        _clock = clock ?? TimeProvider.System;
        // Metadata on the origin of the MCP server travels over the MCP client (its host list and loopback rules).
        _originHttp = new McpOAuthHttpClient(remote.Policy.Options, remote.SharedHttp);
    }

    /// <summary>The OAuth options of the host.</summary>
    public McpOAuthOptions Options => _remote.Policy.Options.OAuth;

    /// <summary>
    /// Runs discovery for a saved remote server. <paramref name="scopeOverride"/> (the administrator's scopes) replaces the scopes
    /// the server asks for. Throws <see cref="McpOAuthException"/> with a message for the administrator.
    /// </summary>
    public async Task<McpOAuthDiscovery> DiscoverAsync(McpServerRecord server, string? scopeOverride, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(server);
        var serverUri = _remote.Policy.ValidateConfigured(server.Url);
        var resource = McpOAuthUris.Canonical(serverUri);

        var challenge = await ProbeAsync(server, serverUri, cancellationToken).ConfigureAwait(false);
        var resourceMetadata = await ReadResourceMetadataAsync(server, serverUri, challenge, cancellationToken).ConfigureAwait(false);

        var issuer = SelectIssuer(server, resourceMetadata.Issuers);
        var metadata = await ReadAuthorizationServerMetadataAsync(issuer, cancellationToken).ConfigureAwait(false);

        var scopes = McpOAuthUris.SplitScopes(scopeOverride);
        if (scopes.Count == 0)
        {
            scopes = McpOAuthUris.SplitScopes(challenge.Scope);
        }

        if (scopes.Count == 0)
        {
            scopes = resourceMetadata.ScopesSupported;
        }

        var authorization = ValidateEndpoint(metadata.Json, "authorization_endpoint", required: true)!;
        var token = ValidateEndpoint(metadata.Json, "token_endpoint", required: true)!;
        var revocation = ValidateEndpointOrNull(metadata.Json, "revocation_endpoint");
        var registration = Text(metadata.Json, "registration_endpoint");
        var methods = Strings(metadata.Json["token_endpoint_auth_methods_supported"]);
        var secretMethod = methods.Count > 0 && methods.Contains("client_secret_basic") && !methods.Contains("client_secret_post")
            ? "client_secret_basic"
            : "client_secret_post";
        var grants = Strings(metadata.Json["grant_types_supported"]);
        return new McpOAuthDiscovery(
            resource,
            issuer,
            authorization,
            token,
            registration,
            revocation,
            scopes,
            grants.Contains("refresh_token"),
            metadata.Json["authorization_response_iss_parameter_supported"]?.GetValueKind() == System.Text.Json.JsonValueKind.True,
            secretMethod,
            metadata.Json["client_id_metadata_document_supported"]?.GetValueKind() == System.Text.Json.JsonValueKind.True);
    }

    private async Task<McpOAuthChallenge> ProbeAsync(McpServerRecord server, Uri serverUri, CancellationToken cancellationToken)
    {
        var sse = McpTransports.Normalize(server.Transport) == McpTransports.Sse;
        using var request = sse
            ? new HttpRequestMessage(HttpMethod.Get, serverUri)
            : new HttpRequestMessage(HttpMethod.Post, serverUri)
            {
                Content = new StringContent(
                    new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = 1,
                        ["method"] = "initialize",
                        ["params"] = new JsonObject
                        {
                            ["protocolVersion"] = "2025-06-18",
                            ["capabilities"] = new JsonObject(),
                            ["clientInfo"] = new JsonObject { ["name"] = "LARI-Client", ["version"] = StdioMcpClient.ResolvePackageVersion() }
                        }
                    }.ToJsonString(),
                    Encoding.UTF8,
                    "application/json")
            };
        request.Headers.TryAddWithoutValidation("Accept", sse ? "text/event-stream" : "application/json, text/event-stream");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, _remote.Policy.Options.RequestTimeoutSeconds)));
        try
        {
            using var response = await _remote.SharedHttp
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                var values = response.Headers.TryGetValues("WWW-Authenticate", out var headers) ? headers : [];
                return McpOAuthChallenge.FirstBearer(values) ?? new McpOAuthChallenge("Bearer", new Dictionary<string, string>());
            }

            if (response.IsSuccessStatusCode)
            {
                throw new McpOAuthNotRequiredException(server.Name);
            }

            var code = (int)response.StatusCode;
            throw new McpOAuthException(code is >= 300 and < 400
                ? $"MCP server '{server.Name}' answered with a redirect, which is not followed."
                : $"MCP server '{server.Name}' answered HTTP {code} instead of asking for authorization.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new McpOAuthException($"MCP server '{server.Name}' did not answer within {_remote.Policy.Options.RequestTimeoutSeconds} seconds.");
        }
        catch (HttpRequestException exception)
        {
            throw new McpOAuthException($"MCP server '{server.Name}' could not be reached: {exception.InnerException?.Message ?? exception.Message}");
        }
    }

    private sealed record ResourceMetadata(IReadOnlyList<string> Issuers, IReadOnlyList<string> ScopesSupported);

    private async Task<ResourceMetadata> ReadResourceMetadataAsync(
        McpServerRecord server, Uri serverUri, McpOAuthChallenge challenge, CancellationToken cancellationToken)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(challenge.ResourceMetadata))
        {
            candidates.Add(challenge.ResourceMetadata.Trim());
        }
        else
        {
            var path = serverUri.AbsolutePath.TrimEnd('/');
            var origin = McpOAuthUris.Origin(serverUri);
            if (path.Length > 0)
            {
                candidates.Add($"{origin}/.well-known/oauth-protected-resource{path}");
            }

            candidates.Add($"{origin}/.well-known/oauth-protected-resource");
        }

        string failure = "No protected resource metadata was found.";
        foreach (var candidate in candidates)
        {
            JsonObject json;
            try
            {
                json = await FetchMetadataAsync(candidate, serverUri, cancellationToken).ConfigureAwait(false);
            }
            catch (McpOAuthMetadataMissingException exception)
            {
                failure = exception.Message;
                continue;
            }

            var declared = Text(json, "resource");
            if (declared is null || !Uri.TryCreate(declared, UriKind.Absolute, out var declaredUri)
                || !string.Equals(McpOAuthUris.Canonical(declaredUri), McpOAuthUris.Canonical(serverUri), StringComparison.Ordinal))
            {
                throw new McpOAuthException(
                    $"The protected resource metadata of MCP server '{server.Name}' names a different resource than the configured URL, so it was not used.");
            }

            var issuers = Strings(json["authorization_servers"]);
            if (issuers.Count == 0)
            {
                throw new McpOAuthException($"The protected resource metadata of MCP server '{server.Name}' names no authorization server.");
            }

            return new ResourceMetadata(issuers, Strings(json["scopes_supported"]));
        }

        throw new McpOAuthException($"MCP server '{server.Name}' asked for authorization but {failure}");
    }

    private string SelectIssuer(McpServerRecord server, IReadOnlyList<string> issuers)
    {
        McpEndpointRejectedException? first = null;
        foreach (var issuer in issuers)
        {
            try
            {
                var uri = _authHttp.Policy.ValidateEndpoint(issuer);
                if (!string.IsNullOrEmpty(uri.Query))
                {
                    throw new McpEndpointRejectedException("The authorization server issuer must not contain a query.");
                }

                return issuer;
            }
            catch (McpEndpointRejectedException exception)
            {
                first ??= exception;
            }
        }

        throw new McpOAuthException(
            $"MCP server '{server.Name}' names no authorization server this host accepts. {first?.Message}");
    }

    private sealed record AuthorizationServerMetadata(JsonObject Json);

    private async Task<AuthorizationServerMetadata> ReadAuthorizationServerMetadataAsync(string issuer, CancellationToken cancellationToken)
    {
        var uri = new Uri(issuer);
        var origin = McpOAuthUris.Origin(uri);
        var path = uri.AbsolutePath.TrimEnd('/');
        List<string> candidates = path.Length > 0
            ? [
                $"{origin}/.well-known/oauth-authorization-server{path}",
                $"{origin}/.well-known/openid-configuration{path}",
                $"{issuer.TrimEnd('/')}/.well-known/openid-configuration"
            ]
            : [
                $"{origin}/.well-known/oauth-authorization-server",
                $"{origin}/.well-known/openid-configuration"
            ];

        string failure = "no metadata was found";
        foreach (var candidate in candidates)
        {
            JsonObject json;
            try
            {
                json = await FetchMetadataAsync(candidate, null, cancellationToken).ConfigureAwait(false);
            }
            catch (McpOAuthMetadataMissingException exception)
            {
                failure = exception.Message;
                continue;
            }

            if (!string.Equals(Text(json, "issuer"), issuer, StringComparison.Ordinal))
            {
                throw new McpOAuthException(
                    $"The authorization server metadata of host '{uri.Host}' names a different issuer than the one it was requested for, so it was not used.");
            }

            var challenges = Strings(json["code_challenge_methods_supported"]);
            if (!challenges.Contains("S256"))
            {
                throw new McpOAuthException(
                    $"The authorization server on host '{uri.Host}' does not advertise PKCE with S256 (code_challenge_methods_supported), so the sign-in was refused.");
            }

            var responseTypes = Strings(json["response_types_supported"]);
            if (json["response_types_supported"] is not null && !responseTypes.Contains("code"))
            {
                throw new McpOAuthException($"The authorization server on host '{uri.Host}' does not support the authorization code flow.");
            }

            var grants = Strings(json["grant_types_supported"]);
            if (json["grant_types_supported"] is not null && !grants.Contains("authorization_code"))
            {
                throw new McpOAuthException($"The authorization server on host '{uri.Host}' does not support the authorization_code grant.");
            }

            return new AuthorizationServerMetadata(json);
        }

        throw new McpOAuthException($"The authorization server on host '{uri.Host}': {failure}.");
    }

    private sealed class McpOAuthMetadataMissingException(string message) : Exception(message);

    /// <summary>Fetches a metadata document (cached for the shorter of its max-age and 10 minutes); a missing one is reported as "missing".</summary>
    private async Task<JsonObject> FetchMetadataAsync(string url, Uri? mcpServerUri, CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        if (_cache.TryGet(url, now, out var cached))
        {
            return (JsonObject)cached.DeepClone();
        }

        Uri validated;
        McpOAuthHttpClient http;
        if (mcpServerUri is not null && Uri.TryCreate(url, UriKind.Absolute, out var candidate) && McpOAuthUris.SameOrigin(candidate, mcpServerUri))
        {
            validated = _remote.Policy.ValidateAnnouncedEndpoint(mcpServerUri, url);
            http = _originHttp;
        }
        else
        {
            try
            {
                validated = _authHttp.Policy.ValidateEndpoint(url);
            }
            catch (McpEndpointRejectedException exception)
            {
                throw new McpOAuthException(exception.Message);
            }

            http = _authHttp;
        }

        var response = await http.GetJsonAsync(validated, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccess || response.Json is null)
        {
            throw new McpOAuthMetadataMissingException(
                $"the metadata document on host '{validated.Host}' could not be read (HTTP {response.Status})");
        }

        var ttl = response.MaxAge is { } maxAge && maxAge < MaxCache ? maxAge : MaxCache;
        if (ttl > TimeSpan.Zero)
        {
            _cache.Set(url, (JsonObject)response.Json.DeepClone(), now + ttl, now);
        }

        return response.Json;
    }

    private string? ValidateEndpointOrNull(JsonObject json, string name)
    {
        try
        {
            return ValidateEndpoint(json, name, required: false);
        }
        catch (McpOAuthException)
        {
            // An optional endpoint the policy does not accept is ignored (a revocation that cannot be reached is best effort anyway).
            return null;
        }
    }

    private string? ValidateEndpoint(JsonObject json, string name, bool required)
    {
        var value = Text(json, name);
        if (value is null)
        {
            return required
                ? throw new McpOAuthException($"The authorization server metadata has no {name}.")
                : null;
        }

        try
        {
            return _authHttp.Policy.ValidateEndpoint(value).AbsoluteUri;
        }
        catch (McpEndpointRejectedException exception)
        {
            throw new McpOAuthException($"The {name} of the authorization server was refused: {exception.Message}");
        }
    }

    private static string? Text(JsonObject json, string name)
        => json[name] is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) && text.Length <= 2048
            ? text.Trim()
            : null;

    private static IReadOnlyList<string> Strings(JsonNode? node)
        => node is JsonArray array
            ? array.Select(item => item is JsonValue value && value.TryGetValue<string>(out var text) ? text : null)
                .Where(text => !string.IsNullOrWhiteSpace(text) && text!.Length <= 2048)
                .Select(text => text!.Trim()).Take(64).ToArray()
            : [];

    /// <inheritdoc />
    public void Dispose() => _originHttp.Dispose();
}

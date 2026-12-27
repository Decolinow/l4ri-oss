using Lari.AI.Core.Integrations.Domain;
using Lari.AI.Core.Integrations.Mcp;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Lari.AI.Runtime.Integrations.Mcp;

/// <summary>
/// The authentication a remote MCP server may have: a header taken from a tenant secret, as for API tools. Only a bearer token
/// (<c>Authorization: Bearer ...</c>) and an API key in a named header are supported.
/// </summary>
public static partial class McpAuthentication
{
    // Headers the transport itself sets or that would break the framing of the request.
    private static readonly HashSet<string> ReservedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Content-Length", "Content-Type", "Transfer-Encoding", "Connection", "Accept", "Cache-Control",
        "Mcp-Session-Id", "MCP-Protocol-Version", "Last-Event-ID"
    };

    [GeneratedRegex("^[!#$%&'*+\\-.^_`|~0-9A-Za-z]+$", RegexOptions.CultureInvariant)]
    private static partial Regex HeaderNamePattern();

    /// <summary>
    /// Checks the shape of an authentication (not that the secret exists). Throws <see cref="ArgumentException"/> with a message
    /// for the administrator. <c>null</c> and <c>None</c> are valid.
    /// </summary>
    public static void Validate(ApiToolAuthentication? authentication)
    {
        if (authentication is null || authentication.Type == ApiToolAuthenticationType.None)
        {
            return;
        }

        if (authentication.Type is not (ApiToolAuthenticationType.Bearer or ApiToolAuthenticationType.ApiKey))
        {
            throw new ArgumentException("An MCP server supports bearer and API key authentication only.");
        }

        if (string.IsNullOrWhiteSpace(authentication.SecretKey))
        {
            throw new ArgumentException("Choose the secret that holds the credential.");
        }

        if (authentication.Type == ApiToolAuthenticationType.ApiKey)
        {
            var name = authentication.HeaderName?.Trim();
            if (string.IsNullOrEmpty(name) || !HeaderNamePattern().IsMatch(name))
            {
                throw new ArgumentException("API key authentication needs a valid header name.");
            }

            if (ReservedHeaders.Contains(name))
            {
                throw new ArgumentException($"The header '{name}' cannot be used for authentication.");
            }
        }
    }
}

/// <summary>
/// Creates the client of a remote MCP server (<c>http</c> or <c>sse</c>) from its record. It owns the operator policy
/// (<see cref="McpEndpointPolicy"/>) and the one HTTP client that every remote server uses: no redirects, no ambient proxy,
/// and connections only to addresses the policy accepts. The credential is not read here: the client resolves it from the
/// tenant's secret store for every request, after the address of that request passed the policy.
/// </summary>
public sealed class McpRemoteClientFactory : IDisposable
{
    private readonly IntegrationSecrets? _secrets;
    private readonly OAuth.McpOAuthTokenService? _oauth;
    private readonly Lazy<HttpClient> _http;
    private readonly bool _ownsHttp;
    private readonly Microsoft.Extensions.Logging.ILogger<McpRemoteClientFactory>? _logger;

    /// <summary>
    /// Creates a factory for remote MCP clients bound to the options; the secrets, HTTP client and OAuth service are optional.
    /// </summary>
    public McpRemoteClientFactory(
        McpRemoteOptions options,
        IntegrationSecrets? secrets = null,
        HttpClient? http = null,
        OAuth.McpOAuthTokenService? oauth = null,
        Microsoft.Extensions.Logging.ILogger<McpRemoteClientFactory>? logger = null)
    {
        _logger = logger;
        ArgumentNullException.ThrowIfNull(options);
        Policy = new McpEndpointPolicy(options);
        _secrets = secrets;
        _oauth = oauth;
        _ownsHttp = http is null;
        // The stream of the legacy transport stays open, so the client has no overall timeout; each request has its own.
        _http = new Lazy<HttpClient>(() => http ?? new HttpClient(Policy.CreateHandler(), disposeHandler: true)
        {
            Timeout = System.Threading.Timeout.InfiniteTimeSpan
        });
    }

    /// <summary>The endpoint policy applied to every client the factory creates.</summary>
    public McpEndpointPolicy Policy { get; }

    /// <summary>The one HTTP client of every remote server (policy-checked handler, no redirects).</summary>
    internal HttpClient SharedHttp => _http.Value;

    /// <summary>
    /// Checks the URL and authentication of a remote server definition: the address against the operator policy and the shape
    /// of the authentication. Throws <see cref="ArgumentException"/>.
    /// </summary>
    public void ValidateDefinition(string? url, ApiToolAuthentication? authentication)
    {
        Policy.ValidateConfigured(url);
        McpAuthentication.Validate(authentication);
    }

    /// <summary>
    /// Creates a client that is not yet initialized. The caller initializes it and disposes it. A per-user server needs the
    /// overload with the user.
    /// </summary>
    public IMcpClient Create(McpServerRecord server, string tenantId) => Create(server, tenantId, null);

    /// <summary>
    /// Creates a client for a call of <paramref name="userId"/>: for a per-user OAuth server it sends that user's token and no
    /// other. Throws <see cref="OAuth.McpOAuthAuthorizationRequiredException"/> for a per-user server without a user.
    /// </summary>
    public IMcpClient Create(McpServerRecord server, string tenantId, string? userId)
    {
        ArgumentNullException.ThrowIfNull(server);
        if (OAuth.McpOAuthTokenService.SubjectFor(server, tenantId, userId) is null)
        {
            throw OAuth.McpOAuthAuthorizationRequiredException.For(server, again: false);
        }

        var (authenticator, hooks) = server.OAuth is not null
            ? CreateOAuthCredential(server, tenantId, userId)
            : (CreateAuthenticator(server.Authentication, tenantId), null);
        RemoteMcpClient client = McpTransports.Normalize(server.Transport) switch
        {
            McpTransports.Http => new StreamableHttpMcpClient(server.Url ?? string.Empty, server.Name, _http.Value, Policy, authenticator, hooks),
            McpTransports.Sse => new SseMcpClient(server.Url ?? string.Empty, server.Name, _http.Value, Policy, authenticator, hooks),
            _ => throw new ArgumentException($"The transport '{server.Transport}' is not a remote MCP transport.")
        };
        client.Logger = _logger;
        return client;
    }

    /// <summary>
    /// A hash of what identifies a pooled remote session: transport, address and how the credential is chosen. The value of the
    /// secret is not part of it; it is read for every request.
    /// </summary>
    public static string Fingerprint(McpServerRecord server)
    {
        var authentication = server.Authentication;
        var text = new StringBuilder()
            .Append(McpTransports.Normalize(server.Transport)).Append('\0')
            .Append(server.Url).Append('\0')
            .Append(authentication?.Type.ToString()).Append('\0')
            .Append(authentication?.SecretKey).Append('\0')
            .Append(authentication?.HeaderName).Append('\0')
            .Append(server.OAuth is null ? string.Empty : "oauth\0")
            .ToString();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    /// <summary>
    /// The pool fingerprint of a session: <see cref="Fingerprint(McpServerRecord)"/>, plus for an OAuth server the id of its
    /// connection, which changes on every authorization so a session of an earlier grant is not reused. Never a token.
    /// </summary>
    public ValueTask<string> FingerprintAsync(McpServerRecord server, string tenantId, CancellationToken cancellationToken = default)
        => FingerprintAsync(server, tenantId, null, cancellationToken);

    /// <summary>The same for the connection a call of <paramref name="userId"/> uses.</summary>
    public async ValueTask<string> FingerprintAsync(
        McpServerRecord server, string tenantId, string? userId, CancellationToken cancellationToken)
    {
        var fingerprint = Fingerprint(server);
        if (server.OAuth is null || _oauth is null)
        {
            return fingerprint;
        }

        var connectionId = await _oauth.GetConnectionIdAsync(tenantId, server, userId, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint + connectionId?.ToString("N"))));
    }

    // The access token is read for every request (after the address passed the policy), so a refreshed token is used by the next one.
    private (Func<CancellationToken, ValueTask<McpAuthHeader?>> Authenticator, McpRemoteAuthHooks Hooks) CreateOAuthCredential(
        McpServerRecord server, string tenantId, string? userId)
    {
        var oauth = _oauth
            ?? throw new InvalidOperationException($"MCP server '{server.Name}' uses OAuth sign-in, which is not available on this host.");
        string? lastToken = null;
        Func<CancellationToken, ValueTask<McpAuthHeader?>> authenticator = async cancellationToken =>
        {
            var token = await oauth.GetAccessTokenAsync(tenantId, server, userId, cancellationToken).ConfigureAwait(false);
            lastToken = token;
            return new McpAuthHeader("Authorization", "Bearer " + token, token);
        };
        var hooks = new McpRemoteAuthHooks(
            async cancellationToken => lastToken is { } rejected
                && await oauth.RefreshAfterRejectionAsync(tenantId, server, rejected, userId, cancellationToken).ConfigureAwait(false),
            (scopes, cancellationToken) => oauth.RecordInsufficientScopeAsync(tenantId, server, scopes, userId, cancellationToken));
        return (authenticator, hooks);
    }

    private Func<CancellationToken, ValueTask<McpAuthHeader?>>? CreateAuthenticator(ApiToolAuthentication? authentication, string tenantId)
    {
        if (authentication is null || authentication.Type == ApiToolAuthenticationType.None)
        {
            return null;
        }

        McpAuthentication.Validate(authentication);
        var secretKey = authentication.SecretKey!.Trim();
        var type = authentication.Type;
        var headerName = authentication.HeaderName?.Trim() ?? string.Empty;
        return async cancellationToken =>
        {
            var secrets = _secrets
                ?? throw new InvalidOperationException(
                    $"The secret '{secretKey}' cannot be resolved because no secret store is configured.");
            var secret = await secrets.ResolveAsync(tenantId, secretKey, cancellationToken).ConfigureAwait(false);
            if (secret.Contains('\r') || secret.Contains('\n'))
            {
                throw new InvalidOperationException(
                    $"The secret '{secretKey}' contains newline characters, which a header cannot carry.");
            }

            return type == ApiToolAuthenticationType.Bearer
                ? new McpAuthHeader("Authorization", "Bearer " + secret, secret)
                : new McpAuthHeader(headerName, secret, secret);
        };
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_ownsHttp && _http.IsValueCreated)
        {
            _http.Value.Dispose();
        }
    }
}

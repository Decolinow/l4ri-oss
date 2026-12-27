using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Web;

namespace Lari.AI.Testing.FakeOAuth;

/// <summary>One request the fake received. <see cref="Form"/> is the decoded form body of the token, registration-less and revoke calls.</summary>
public sealed record FakeOAuthRequest(
    string Method,
    string Path,
    string Query,
    IReadOnlyDictionary<string, string> Headers,
    string Body,
    IReadOnlyDictionary<string, string> Form)
{
    public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;

    public string? RpcMethod => Body.Length > 0 && Body[0] == '{' ? JsonNode.Parse(Body)?["method"]?.ToString() : null;
}

/// <summary>
/// A loopback server that is, at the same origin, an OAuth authorization server (RFC 8414 metadata, RFC 7591 registration,
/// authorization code with PKCE S256, refresh with optional rotation, RFC 7009 revocation) and an MCP resource server (RFC 9728
/// metadata, Streamable HTTP at <see cref="McpPath"/> and legacy SSE at <see cref="SsePath"/>) that accepts only the access tokens it
/// issued and has not expired or revoked. The properties are switches the tests flip to produce the awkward cases.
/// </summary>
public sealed class FakeOAuthServer : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly Task _loop;
    private readonly CancellationTokenSource _stopping = new();
    private readonly object _gate = new();
    private readonly List<FakeOAuthRequest> _requests = [];
    private readonly ConcurrentDictionary<string, IssuedCode> _codes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IssuedToken> _accessTokens = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, RefreshGrant> _refreshTokens = new(StringComparer.Ordinal);
    private readonly HashSet<string> _clients = new(StringComparer.Ordinal);
    private readonly List<string> _deletedClients = [];
    private readonly List<(StreamWriter Writer, TaskCompletionSource Done, string Token)> _sseStreams = [];
    private int _counter;

    public FakeOAuthServer(string mcpPath = "/mcp")
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        Origin = $"http://127.0.0.1:{port}";
        _listener.Prefixes.Add(Origin + "/");
        _listener.Start();
        McpPath = mcpPath;
        _clients.Add(PreRegisteredClientId);
        _loop = Task.Run(AcceptAsync);
    }

    // ---- addresses --------------------------------------------------------------------------------------------------

    /// <summary>The origin (scheme, host and port), without a trailing slash. It is also the issuer unless <see cref="IssuerOverride"/> is set.</summary>
    public string Origin { get; }

    public string Host => "127.0.0.1";

    public string McpPath { get; }

    public string McpUrl => Origin + McpPath;

    public string SsePath { get; } = "/sse";

    public string SseUrl => Origin + SsePath;

    public string Issuer => IssuerOverride ?? Origin;

    // ---- switches: discovery ----------------------------------------------------------------------------------------

    /// <summary>Put <c>resource_metadata</c> in the 401 challenge (the default). Off: the client must try the well-known addresses.</summary>
    public bool PrmInChallenge { get; set; } = true;

    /// <summary>Serve the metadata at the path variant (<c>/.well-known/oauth-protected-resource/mcp</c>) as well as at the root.</summary>
    public bool PrmAtPathVariant { get; set; } = true;

    public bool PrmAtRoot { get; set; } = true;

    /// <summary>The <c>resource</c> the protected resource metadata declares (default: the MCP URL).</summary>
    public string? PrmResourceOverride { get; set; }

    /// <summary>The authorization server list of the protected resource metadata (default: this server).</summary>
    public string[]? PrmAuthorizationServers { get; set; }

    public string[]? ScopesSupported { get; set; }

    /// <summary>The <c>scope</c> parameter of the 401 challenge.</summary>
    public string? ChallengeScope { get; set; }

    public bool AsMetadataAtOAuthPath { get; set; } = true;

    public bool AsMetadataAtOpenIdPath { get; set; } = true;

    /// <summary>The <c>issuer</c> the authorization server metadata claims (a mismatch is refused by the client).</summary>
    public string? IssuerOverride { get; set; }

    public bool AdvertisePkceS256 { get; set; } = true;

    public bool AdvertiseRegistration { get; set; } = true;

    public bool AdvertiseRevocation { get; set; } = true;

    public bool AdvertiseIssParameter { get; set; }

    /// <summary>Advertise <c>client_id_metadata_document_supported</c>.</summary>
    public bool AdvertiseClientMetadataDocument { get; set; }

    /// <summary>Replaces <c>token_endpoint</c> in the metadata (for the private-address and redirect refusal tests).</summary>
    public string? TokenEndpointOverride { get; set; }

    public string? AuthorizationEndpointOverride { get; set; }

    public string[] TokenAuthMethods { get; set; } = ["none", "client_secret_post"];

    // ---- switches: registration and authorization ------------------------------------------------------------------

    /// <summary>The client id of a client "registered by hand" with this authorization server.</summary>
    public string PreRegisteredClientId { get; } = "pre-registered-client";

    public string PreRegisteredClientSecret { get; } = "pre-registered-secret";

    public bool RegistrationIssuesSecret { get; set; }

    public bool RegistrationFails { get; set; }

    /// <summary>The registration answer carries the RFC 7592 <c>registration_client_uri</c> and <c>registration_access_token</c>.</summary>
    public bool RegistrationIssuesManagementToken { get; set; }

    /// <summary>The status a deletion of a registered client is answered with.</summary>
    public int ClientDeletionStatus { get; set; } = 204;

    /// <summary>The clients deleted with their registration access token.</summary>
    public IReadOnlyList<string> DeletedClients
    {
        get
        {
            lock (_gate)
            {
                return _deletedClients.ToArray();
            }
        }
    }

    /// <summary>The next authorization redirects with this error (for example <c>access_denied</c>) instead of a code. Cleared after one use.</summary>
    public string? NextAuthorizationError { get; set; }

    /// <summary>The <c>iss</c> appended to the redirect (RFC 9207); null leaves it out.</summary>
    public string? IssInRedirect { get; set; }

    // ---- switches: tokens --------------------------------------------------------------------------------------------

    public int AccessTokenLifetimeSeconds { get; set; } = 3600;

    public bool OmitExpiresIn { get; set; }

    public bool IssueRefreshToken { get; set; } = true;

    public bool RotateRefreshToken { get; set; } = true;

    /// <summary>The scope the token response grants (default: the requested scope).</summary>
    public string? GrantedScopeOverride { get; set; }

    /// <summary>While set, every refresh answers this: <c>invalid_grant</c> (HTTP 400) or <c>500</c> (a transient failure).</summary>
    public string? RefreshFailure { get; set; }

    public int TokenDelayMilliseconds { get; set; }

    /// <summary>Scope the MCP server requires; a token without it gets 403 <c>insufficient_scope</c>.</summary>
    public string? RequiredMcpScope { get; set; }

    public int RevokeStatus { get; set; } = 200;

    // ---- observation -------------------------------------------------------------------------------------------------

    public IReadOnlyList<FakeOAuthRequest> Requests
    {
        get
        {
            lock (_gate)
            {
                return _requests.ToArray();
            }
        }
    }

    public IReadOnlyList<FakeOAuthRequest> RequestsTo(string path) => Requests.Where(request => request.Path == path).ToArray();

    public int TokenRequestCount(string grantType) => Requests.Count(request =>
        request.Path == "/token" && request.Form.TryGetValue("grant_type", out var value) && value == grantType);

    public int McpRequestCount => Requests.Count(request => request.Path == McpPath || request.Path == SsePath || request.Path == "/messages");

    public int RegistrationCount => RequestsTo("/register").Count;

    public int RevokeCount => RequestsTo("/revoke").Count;

    /// <summary>The access token issued last (a test helper; the product never exposes one).</summary>
    public string? LastAccessToken { get; private set; }

    public string? LastRefreshToken { get; private set; }

    public JsonNode? LastRegistration { get; private set; }

    /// <summary>Every access token issued so far stops being accepted (the next MCP call answers 401).</summary>
    public void RevokeAllAccessTokens()
    {
        foreach (var token in _accessTokens.Values)
        {
            token.Revoked = true;
        }
    }

    /// <summary>Every refresh token issued so far stops working (the next refresh answers <c>invalid_grant</c>).</summary>
    public void RevokeAllRefreshTokens()
    {
        foreach (var grant in _refreshTokens.Values)
        {
            grant.Revoked = true;
        }
    }

    // ---- the browser ------------------------------------------------------------------------------------------------

    /// <summary>
    /// Plays the browser: opens the authorization address without following redirects and returns the address the
    /// authorization server sent it back to (the callback address with <c>code</c> and <c>state</c>, or with an error).
    /// </summary>
    public static async Task<Uri> ApproveAsync(string authorizationUrl)
    {
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        using var response = await client.GetAsync(authorizationUrl);
        if ((int)response.StatusCode is < 300 or >= 400 || response.Headers.Location is null)
        {
            throw new InvalidOperationException($"The authorization server answered HTTP {(int)response.StatusCode}.");
        }

        return response.Headers.Location;
    }

    /// <summary>The query values of a redirect address.</summary>
    public static IReadOnlyDictionary<string, string> QueryOf(Uri uri)
    {
        var values = HttpUtility.ParseQueryString(uri.Query);
        return values.AllKeys.Where(key => key is not null).ToDictionary(key => key!, key => values[key]!, StringComparer.Ordinal);
    }

    // ---- server ------------------------------------------------------------------------------------------------------

    private async Task AcceptAsync()
    {
        while (!_stopping.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception)
            {
                return;
            }

            _ = Task.Run(() => ServeAsync(context));
        }
    }

    private async Task ServeAsync(HttpListenerContext context)
    {
        try
        {
            string body;
            using (var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8))
            {
                body = await reader.ReadToEndAsync();
            }

            var headers = context.Request.Headers.AllKeys
                .Where(key => key is not null)
                .ToDictionary(key => key!, key => context.Request.Headers[key]!, StringComparer.OrdinalIgnoreCase);
            var form = new Dictionary<string, string>(StringComparer.Ordinal);
            if (context.Request.ContentType?.StartsWith("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase) == true)
            {
                var parsed = HttpUtility.ParseQueryString(body);
                foreach (var key in parsed.AllKeys.Where(key => key is not null))
                {
                    form[key!] = parsed[key]!;
                }
            }

            var request = new FakeOAuthRequest(
                context.Request.HttpMethod,
                context.Request.Url!.AbsolutePath,
                context.Request.Url.Query,
                headers,
                body,
                form);
            lock (_gate)
            {
                _requests.Add(request);
            }

            await RouteAsync(context, request);
        }
        catch (Exception)
        {
            // The client went away or the server is stopping.
        }
        finally
        {
            try
            {
                context.Response.Close();
            }
            catch (Exception)
            {
                // Already closed.
            }
        }
    }

    private async Task RouteAsync(HttpListenerContext context, FakeOAuthRequest request)
    {
        var path = request.Path;
        if (path.StartsWith("/.well-known/", StringComparison.Ordinal))
        {
            await ServeMetadataAsync(context, path);
            return;
        }

        switch (path)
        {
            case "/authorize":
                Authorize(context, request);
                return;
            case "/token":
                await TokenAsync(context, request);
                return;
            case "/register":
                await RegisterAsync(context, request);
                return;
            case "/revoke":
                Revoke(context, request);
                return;
        }

        if (path.StartsWith("/register/", StringComparison.Ordinal) && request.Method == "DELETE")
        {
            DeleteClient(context, request, path["/register/".Length..]);
            return;
        }

        if (path == McpPath)
        {
            await McpAsync(context, request);
        }
        else if (path == SsePath)
        {
            await SseAsync(context, request);
        }
        else if (path == "/messages")
        {
            await MessageAsync(context, request);
        }
        else
        {
            Status(context, 404);
        }
    }

    // ---- metadata ----------------------------------------------------------------------------------------------------

    private async Task ServeMetadataAsync(HttpListenerContext context, string path)
    {
        var prm = $"/.well-known/oauth-protected-resource";
        if ((path == prm && PrmAtRoot) || (path == prm + McpPath && PrmAtPathVariant) || (path == prm + SsePath && PrmAtPathVariant))
        {
            var resource = PrmResourceOverride ?? (path.EndsWith(SsePath, StringComparison.Ordinal) ? SseUrl : McpUrl);
            var json = new JsonObject
            {
                ["resource"] = resource,
                ["authorization_servers"] = new JsonArray((PrmAuthorizationServers ?? [Issuer]).Select(server => (JsonNode)server).ToArray()),
                ["bearer_methods_supported"] = new JsonArray("header")
            };
            if (ScopesSupported is not null)
            {
                json["scopes_supported"] = new JsonArray(ScopesSupported.Select(scope => (JsonNode)scope).ToArray());
            }

            await JsonAsync(context, json);
            return;
        }

        if ((path == "/.well-known/oauth-authorization-server" && AsMetadataAtOAuthPath)
            || (path == "/.well-known/openid-configuration" && AsMetadataAtOpenIdPath))
        {
            var json = new JsonObject
            {
                ["issuer"] = Issuer,
                ["authorization_endpoint"] = AuthorizationEndpointOverride ?? Origin + "/authorize",
                ["token_endpoint"] = TokenEndpointOverride ?? Origin + "/token",
                ["response_types_supported"] = new JsonArray("code"),
                ["grant_types_supported"] = new JsonArray("authorization_code", "refresh_token"),
                ["token_endpoint_auth_methods_supported"] = new JsonArray(TokenAuthMethods.Select(method => (JsonNode)method).ToArray())
            };
            if (AdvertisePkceS256)
            {
                json["code_challenge_methods_supported"] = new JsonArray("S256");
            }

            if (AdvertiseRegistration)
            {
                json["registration_endpoint"] = Origin + "/register";
            }

            if (AdvertiseRevocation)
            {
                json["revocation_endpoint"] = Origin + "/revoke";
            }

            if (AdvertiseClientMetadataDocument)
            {
                json["client_id_metadata_document_supported"] = true;
            }

            if (AdvertiseIssParameter)
            {
                json["authorization_response_iss_parameter_supported"] = true;
            }

            await JsonAsync(context, json);
            return;
        }

        Status(context, 404);
    }

    // ---- registration, authorization, token, revoke ------------------------------------------------------------------

    private async Task RegisterAsync(HttpListenerContext context, FakeOAuthRequest request)
    {
        if (RegistrationFails)
        {
            await JsonAsync(context, new JsonObject { ["error"] = "invalid_client_metadata" }, 400);
            return;
        }

        LastRegistration = JsonNode.Parse(request.Body);
        var id = $"dyn-client-{Interlocked.Increment(ref _counter)}";
        lock (_gate)
        {
            _clients.Add(id);
        }

        var json = new JsonObject
        {
            ["client_id"] = id,
            ["redirect_uris"] = LastRegistration?["redirect_uris"]?.DeepClone(),
            ["token_endpoint_auth_method"] = RegistrationIssuesSecret ? "client_secret_post" : "none"
        };
        if (RegistrationIssuesSecret)
        {
            json["client_secret"] = "dyn-secret-" + id;
        }

        if (RegistrationIssuesManagementToken)
        {
            json["registration_client_uri"] = Origin + "/register/" + id;
            json["registration_access_token"] = "management-" + id;
        }

        await JsonAsync(context, json, 201);
    }

    private void DeleteClient(HttpListenerContext context, FakeOAuthRequest request, string id)
    {
        if (request.Header("Authorization") != "Bearer management-" + id)
        {
            Status(context, 401);
            return;
        }

        if (ClientDeletionStatus is >= 200 and < 300)
        {
            lock (_gate)
            {
                _clients.Remove(id);
                _deletedClients.Add(id);
            }
        }

        Status(context, ClientDeletionStatus);
    }

    private void Authorize(HttpListenerContext context, FakeOAuthRequest request)
    {
        var query = HttpUtility.ParseQueryString(request.Query);
        string? Q(string name) => query[name];
        var redirect = Q("redirect_uri");
        bool known;
        lock (_gate)
        {
            known = Q("client_id") is { } clientId && _clients.Contains(clientId);
        }

        if (!known || string.IsNullOrEmpty(redirect) || Q("response_type") != "code")
        {
            Status(context, 400);
            return;
        }

        var state = Q("state");
        string Back(params (string Name, string? Value)[] values)
        {
            var parts = values.Where(pair => pair.Value is not null).Select(pair => $"{pair.Name}={Uri.EscapeDataString(pair.Value!)}");
            return redirect + (redirect.Contains('?') ? "&" : "?") + string.Join('&', parts);
        }

        var error = NextAuthorizationError;
        if (error is not null)
        {
            NextAuthorizationError = null;
            Redirect(context, Back(("error", error), ("state", state), ("iss", IssInRedirect)));
            return;
        }

        if (string.IsNullOrEmpty(Q("code_challenge")) || Q("code_challenge_method") != "S256")
        {
            Redirect(context, Back(("error", "invalid_request"), ("error_description", "PKCE S256 is required"), ("state", state)));
            return;
        }

        var code = "code-" + Random();
        _codes[code] = new IssuedCode(Q("client_id")!, redirect, Q("code_challenge")!, Q("resource"), Q("scope"));
        Redirect(context, Back(("code", code), ("state", state), ("iss", IssInRedirect)));
    }

    private async Task TokenAsync(HttpListenerContext context, FakeOAuthRequest request)
    {
        if (TokenDelayMilliseconds > 0)
        {
            await Task.Delay(TokenDelayMilliseconds, _stopping.Token);
        }

        var form = request.Form;
        var grantType = form.GetValueOrDefault("grant_type");
        if (grantType == "authorization_code")
        {
            if (!form.TryGetValue("code", out var code) || !_codes.TryRemove(code, out var issued))
            {
                await JsonAsync(context, new JsonObject { ["error"] = "invalid_grant", ["error_description"] = "unknown or used code" }, 400);
                return;
            }

            var verifier = form.GetValueOrDefault("code_verifier") ?? string.Empty;
            var challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
            if (challenge != issued.CodeChallenge
                || form.GetValueOrDefault("redirect_uri") != issued.RedirectUri
                || (form.GetValueOrDefault("client_id") ?? ClientIdFromBasic(request)) != issued.ClientId
                || form.GetValueOrDefault("resource") != issued.Resource)
            {
                await JsonAsync(context, new JsonObject { ["error"] = "invalid_grant", ["error_description"] = "verification failed" }, 400);
                return;
            }

            await IssueAsync(context, issued.ClientId, issued.Scope, issued.Resource);
            return;
        }

        if (grantType == "refresh_token")
        {
            if (RefreshFailure == "500")
            {
                Status(context, 500);
                return;
            }

            if (RefreshFailure == "invalid_grant"
                || !form.TryGetValue("refresh_token", out var refresh)
                || !_refreshTokens.TryGetValue(refresh, out var grant)
                || grant.Revoked
                || grant.Used)
            {
                await JsonAsync(context, new JsonObject { ["error"] = "invalid_grant" }, 400);
                return;
            }

            if (RotateRefreshToken)
            {
                grant.Used = true;
            }

            await IssueAsync(context, grant.ClientId, grant.Scope, grant.Resource);
            return;
        }

        await JsonAsync(context, new JsonObject { ["error"] = "unsupported_grant_type" }, 400);
    }

    private static string? ClientIdFromBasic(FakeOAuthRequest request)
    {
        var header = request.Header("Authorization");
        if (header is null || !header.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(header[6..]));
        var colon = decoded.IndexOf(':', StringComparison.Ordinal);
        return colon < 0 ? decoded : decoded[..colon];
    }

    private async Task IssueAsync(HttpListenerContext context, string clientId, string? scope, string? resource)
    {
        var access = "at-" + Random();
        _accessTokens[access] = new IssuedToken(DateTimeOffset.UtcNow.AddSeconds(AccessTokenLifetimeSeconds), GrantedScopeOverride ?? scope);
        LastAccessToken = access;
        var json = new JsonObject { ["access_token"] = access, ["token_type"] = "Bearer" };
        if (!OmitExpiresIn)
        {
            json["expires_in"] = AccessTokenLifetimeSeconds;
        }

        var granted = GrantedScopeOverride ?? scope;
        if (granted is not null)
        {
            json["scope"] = granted;
        }

        if (IssueRefreshToken)
        {
            var refresh = "rt-" + Random();
            _refreshTokens[refresh] = new RefreshGrant(clientId, granted, resource);
            LastRefreshToken = refresh;
            json["refresh_token"] = refresh;
        }

        await JsonAsync(context, json);
    }

    private void Revoke(HttpListenerContext context, FakeOAuthRequest request)
    {
        if (RevokeStatus == 200 && request.Form.TryGetValue("token", out var token))
        {
            if (_refreshTokens.TryGetValue(token, out var grant))
            {
                grant.Revoked = true;
            }

            if (_accessTokens.TryGetValue(token, out var access))
            {
                access.Revoked = true;
            }
        }

        Status(context, RevokeStatus);
    }

    // ---- the protected MCP server -----------------------------------------------------------------------------------

    /// <summary>Returns the bearer token when it is a valid, unexpired, unrevoked token with the required scope; otherwise answers 401 or 403.</summary>
    private bool Authenticate(HttpListenerContext context, FakeOAuthRequest request, string metadataPath)
    {
        var header = request.Header("Authorization");
        var token = header is not null && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header[7..].Trim() : null;
        if (token is null || !_accessTokens.TryGetValue(token, out var issued) || issued.Revoked || issued.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            var challenge = "Bearer";
            var parts = new List<string>();
            if (PrmInChallenge)
            {
                parts.Add($"resource_metadata=\"{Origin}/.well-known/oauth-protected-resource{metadataPath}\"");
            }

            if (ChallengeScope is not null)
            {
                parts.Add($"scope=\"{ChallengeScope}\"");
            }

            if (parts.Count > 0)
            {
                challenge += " " + string.Join(", ", parts);
            }

            Status(context, 401, ("WWW-Authenticate", challenge));
            return false;
        }

        if (RequiredMcpScope is not null && !(issued.Scope ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(RequiredMcpScope))
        {
            Status(context, 403, ("WWW-Authenticate", $"Bearer error=\"insufficient_scope\", scope=\"{RequiredMcpScope}\""));
            return false;
        }

        return true;
    }

    private async Task McpAsync(HttpListenerContext context, FakeOAuthRequest request)
    {
        if (!Authenticate(context, request, McpPath))
        {
            return;
        }

        if (request.Method == "DELETE")
        {
            Status(context, 200);
            return;
        }

        var rpc = request.Body.Length > 0 && request.Body[0] == '{' ? JsonNode.Parse(request.Body) : null;
        var answer = Answer(rpc);
        if (answer is null)
        {
            Status(context, rpc is null ? 400 : 202);
            return;
        }

        var headers = rpc!["method"]?.ToString() == "initialize"
            ? new[] { ("Mcp-Session-Id", "session-" + Interlocked.Increment(ref _counter)) }
            : [];
        await JsonAsync(context, answer, 200, headers);
    }

    private async Task SseAsync(HttpListenerContext context, FakeOAuthRequest request)
    {
        if (!Authenticate(context, request, SsePath))
        {
            return;
        }

        context.Response.StatusCode = 200;
        context.Response.ContentType = "text/event-stream";
        context.Response.SendChunked = true;
        var writer = new StreamWriter(context.Response.OutputStream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var token = request.Header("Authorization")![7..].Trim();
        lock (_gate)
        {
            _sseStreams.Add((writer, done, token));
        }

        await writer.WriteAsync(": hello\n\n");
        await writer.WriteAsync("event: endpoint\ndata: /messages\n\n");
        await Task.WhenAny(done.Task, Task.Delay(Timeout.Infinite, _stopping.Token));
    }

    private async Task MessageAsync(HttpListenerContext context, FakeOAuthRequest request)
    {
        if (!Authenticate(context, request, SsePath))
        {
            return;
        }

        var rpc = request.Body.Length > 0 && request.Body[0] == '{' ? JsonNode.Parse(request.Body) : null;
        if (rpc is null)
        {
            Status(context, 400);
            return;
        }

        Status(context, 202);
        context.Response.Close();
        var answer = Answer(rpc);
        if (answer is null)
        {
            return;
        }

        StreamWriter? target;
        lock (_gate)
        {
            target = _sseStreams.LastOrDefault().Writer;
        }

        if (target is not null)
        {
            await target.WriteAsync("event: message\ndata: " + answer.ToJsonString() + "\n\n");
        }
    }

    private static JsonNode? Answer(JsonNode? rpc)
    {
        var method = rpc?["method"]?.ToString();
        var id = rpc?["id"];
        if (rpc is null || id is null)
        {
            return null;
        }

        JsonNode Result(JsonNode result) => new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result };
        return method switch
        {
            "initialize" => Result(new JsonObject
            {
                ["protocolVersion"] = "2025-06-18",
                ["capabilities"] = new JsonObject(),
                ["serverInfo"] = new JsonObject { ["name"] = "fake-oauth-mcp", ["version"] = "1" }
            }),
            "ping" => Result(new JsonObject()),
            "tools/list" => Result(new JsonObject
            {
                ["tools"] = new JsonArray(new JsonObject
                {
                    ["name"] = "echo",
                    ["description"] = "Echoes",
                    ["inputSchema"] = new JsonObject { ["type"] = "object" }
                })
            }),
            "tools/call" => Result(new JsonObject
            {
                ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "echo:" + rpc["params"]?["arguments"]?["text"] }),
                ["isError"] = false
            }),
            _ => new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id.DeepClone(),
                ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "unknown method" }
            }
        };
    }

    // ---- plumbing ----------------------------------------------------------------------------------------------------

    private static string Random() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    private static void Status(HttpListenerContext context, int status, params (string Name, string Value)[] headers)
    {
        context.Response.StatusCode = status;
        foreach (var (name, value) in headers)
        {
            context.Response.Headers[name] = value;
        }

        context.Response.ContentLength64 = 0;
    }

    private static void Redirect(HttpListenerContext context, string location)
    {
        context.Response.StatusCode = 302;
        context.Response.Headers["Location"] = location;
        context.Response.ContentLength64 = 0;
    }

    private static async Task JsonAsync(HttpListenerContext context, JsonNode body, int status = 200, params (string Name, string Value)[] headers)
    {
        var bytes = Encoding.UTF8.GetBytes(body.ToJsonString());
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        foreach (var (name, value) in headers)
        {
            context.Response.Headers[name] = value;
        }

        context.Response.ContentLength64 = bytes.Length;
        await context.Response.OutputStream.WriteAsync(bytes);
    }

    public async ValueTask DisposeAsync()
    {
        _stopping.Cancel();
        lock (_gate)
        {
            foreach (var stream in _sseStreams)
            {
                stream.Done.TrySetResult();
            }
        }

        try
        {
            _listener.Abort();
        }
        catch (Exception)
        {
            // Already stopped.
        }

        await Task.WhenAny(_loop, Task.Delay(TimeSpan.FromSeconds(2)));
    }

    private sealed record IssuedCode(string ClientId, string RedirectUri, string CodeChallenge, string? Resource, string? Scope);

    private sealed class IssuedToken(DateTimeOffset expiresAt, string? scope)
    {
        public DateTimeOffset ExpiresAt { get; } = expiresAt;

        public string? Scope { get; } = scope;

        public bool Revoked { get; set; }
    }

    private sealed class RefreshGrant(string clientId, string? scope, string? resource)
    {
        public string ClientId { get; } = clientId;

        public string? Scope { get; } = scope;

        public string? Resource { get; } = resource;

        public bool Revoked { get; set; }

        public bool Used { get; set; }
    }
}

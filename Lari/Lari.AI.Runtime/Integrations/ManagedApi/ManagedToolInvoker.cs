using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Integrations.Domain;
using Lari.AI.Core.Integrations.Mcp;
using Lari.AI.Core.Integrations.Ports;
using Lari.AI.Core.Placeholders.Domain;
using Lari.AI.Core.Placeholders.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Integrations.Mcp;
using Lari.AI.Runtime.Integrations;
using Lari.AI.Runtime.Security;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Lari.AI.Runtime.Integrations.ManagedApi;

/// <summary>Invokes the managed API tools and MCP tools of the integration catalog.</summary>
public sealed class ManagedToolInvoker : IToolInvoker
{
    // Hard cap on bytes read from an API tool's response (ManagedApiToolOptions.MaxResponseBytes). This transport
    // safety limit is distinct from the runtime's tool-output materializer and prevents a remote endpoint from forcing
    // unbounded memory use despite ResponseHeadersRead. A response over it is marked truncated in the result.
    private readonly int _maxResponseBytes;

    // MCP tool descriptors have no configurable per-tool timeout (unlike
    // ApiToolRecord.TimeoutSeconds), so a hung stdio server otherwise blocks
    // only on the coarse run-level timeout. Mirrors the runtime's default
    // individual-tool duration. Overridable for tests.
    private static readonly TimeSpan DefaultMcpCallTimeout = TimeSpan.FromSeconds(60);

    private readonly IIntegrationCatalogStore _catalog;
    private readonly HttpClient _httpClient;
    private readonly IPlaceholderTextSubstitutionService? _placeholders;
    private readonly TimeSpan _mcpCallTimeout;
    private readonly McpCommandAllowlist _mcpCommandAllowlist;
    private readonly McpSessionPool? _mcpSessionPool;
    private readonly IntegrationSecrets? _secrets;
    private readonly IntegrationCredentialMigrator? _credentialMigrator;
    private readonly McpRemoteClientFactory? _mcpRemote;

    /// <summary>
    /// Creates the invoker over the catalog and the guarded outbound clients; the other dependencies are optional.
    /// </summary>
    public ManagedToolInvoker(
        IIntegrationCatalogStore catalog,
        OutboundHttpClients outboundHttp,
        IPlaceholderTextSubstitutionService? placeholders = null,
        TimeSpan? mcpCallTimeout = null,
        McpCommandAllowlist? mcpCommandAllowlist = null,
        McpSessionPool? mcpSessionPool = null,
        IntegrationSecrets? secrets = null,
        IntegrationCredentialMigrator? credentialMigrator = null,
        McpRemoteClientFactory? mcpRemote = null,
        ManagedApiToolOptions? apiToolOptions = null)
    {
        _maxResponseBytes = (apiToolOptions ?? new ManagedApiToolOptions()).MaxResponseBytes;
        _mcpRemote = mcpRemote;
        _secrets = secrets;
        _credentialMigrator = credentialMigrator;
        _mcpSessionPool = mcpSessionPool;
        _catalog = catalog;
        _httpClient = outboundHttp.ApiTools;
        _placeholders = placeholders;
        _mcpCallTimeout = mcpCallTimeout ?? DefaultMcpCallTimeout;
        _mcpCommandAllowlist = mcpCommandAllowlist ?? McpCommandAllowlist.Empty;
    }

    /// <inheritdoc />
    public async ValueTask<ToolInvocationResult> InvokeAsync(
        ToolInvocationContext context,
        CancellationToken cancellationToken = default)
    {
        var apiTool = await _catalog.FindApiToolByExposedNameAsync(
            context.ToolName,
            context.TenantId,
            cancellationToken);
        if (apiTool is not null)
        {
            return await InvokeApiAsync(
                apiTool,
                context,
                cancellationToken);
        }

        var server = await _catalog.FindMcpServerByToolNameAsync(
            context.ToolName,
            context.TenantId,
            cancellationToken)
            ?? throw new InvalidOperationException(
                $"Tool '{context.ToolName}' not found.");
        return await InvokeMcpAsync(
            server,
            context,
            cancellationToken);
    }

    private async ValueTask<ToolInvocationResult> InvokeApiAsync(
        ApiToolRecord tool,
        ToolInvocationContext context,
        CancellationToken cancellationToken)
    {
        EnsureTenant(tool.TenantId, context.TenantId);
        if (_credentialMigrator is not null)
        {
            // A definition saved with a raw credential header is moved to a secret the first time it is called.
            tool = await _credentialMigrator.EnsureApiToolAsync(tool, context.TenantId, cancellationToken);
        }

        if (!tool.IsEnabled)
        {
            throw new InvalidOperationException("The API tool is disabled.");
        }

        var arguments = ParseArguments(context.Arguments);
        ApplyDefaultsAndValidate(tool.Parameters, arguments);

        // Resolve placeholders in Endpoint, Headers and Body (Secrets support)
        var resolutionContext = new PlaceholderResolutionContext
        {
            PermissionCeiling = context.PermissionCeiling,
            TenantId = context.TenantId,
            RunId = context.RunId,
            AgentId = AgentId.Create(),
            UserId = context.UserId,
            SessionId = context.SessionId,
            ApprovalGranted = context.ApprovalGranted,
            // Endpoint, header, body and MCP templates are operator-configured; model arguments are rendered after substitution.
            Trust = PlaceholderTrust.OperatorTemplate
        };

        var endpointTemplate = await SubstitutePlaceholdersAsync(tool.EndpointTemplate, resolutionContext, cancellationToken);
        EnsureArgumentsCannotChangeTheAuthority(endpointTemplate);
        EnsurePathArgumentsAreNotDotSegments(endpointTemplate, arguments);
        var endpointText = ApiToolTemplate.Render(
            endpointTemplate,
            arguments,
            encodeForUri: true);
        if (!Uri.TryCreate(endpointText, UriKind.Absolute, out var endpoint)
            || endpoint.Scheme is not ("http" or "https"))
        {
            throw new InvalidOperationException(
                "The template produced an invalid endpoint.");
        }

        // Belt and braces: the URI parser must not have merged or dropped a path segment of the template.
        if (Uri.TryCreate(ApiToolTemplate.RenderEveryPlaceholderAs(endpointTemplate, "x"), UriKind.Absolute, out var shape)
            && shape.AbsolutePath.Split('/').Length != endpoint.AbsolutePath.Split('/').Length)
        {
            throw new ArgumentException("An argument changed the structure of the endpoint path.");
        }

        using var request = new HttpRequestMessage(
            new HttpMethod(tool.HttpMethod),
            endpoint);
        foreach (var header in tool.Headers)
        {
            var headerTemplate = await SubstitutePlaceholdersAsync(header.Value, resolutionContext, cancellationToken);
            var value = ApiToolTemplate.RenderPlain(
                headerTemplate,
                arguments);
            if (value.Contains('\r') || value.Contains('\n'))
            {
                // The header *template* is already checked for CRLF at
                // authoring time (DefaultIntegrationManagementService), but
                // a model-supplied runtime argument substituted into it is
                // not — and TryAddWithoutValidation explicitly bypasses
                // .NET's own header-value format validation.
                throw new InvalidOperationException(
                    $"The parameter value used in header '{header.Key}' contains newline characters, which is not allowed.");
            }

            if (!request.Headers.TryAddWithoutValidation(header.Key, value))
            {
                request.Content ??= new StringContent(string.Empty);
                request.Content.Headers.TryAddWithoutValidation(
                    header.Key,
                    value);
            }
        }

        await ApplyAuthenticationAsync(request, tool, context.TenantId, cancellationToken);

        if (!string.IsNullOrWhiteSpace(tool.BodyTemplate)
            && tool.HttpMethod is not ("GET" or "HEAD"))
        {
            var bodyTemplate = await SubstitutePlaceholdersAsync(tool.BodyTemplate, resolutionContext, cancellationToken);
            var body = ApiToolTemplate.Render(
                bodyTemplate,
                arguments,
                ApiToolTemplate.BodyEncodingFor(tool.ContentType));
            request.Content = new StringContent(
                body,
                Encoding.UTF8);
            request.Content.Headers.ContentType =
                MediaTypeHeaderValue.Parse(tool.ContentType);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(tool.TimeoutSeconds));
        using var response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            timeout.Token);
        var (content, truncated) = await ReadBoundedContentAsync(response.Content, _maxResponseBytes, timeout.Token);
        return new ToolInvocationResult(
            context.ToolUseId,
            BuildApiResponse(response, content, truncated),
            IsError: !response.IsSuccessStatusCode)
        {
            ErrorCode = response.IsSuccessStatusCode ? null : ToolErrorCodes.ToolError,
            IsRetryable = (int)response.StatusCode is 408 or 429 or >= 500
        };
    }

    /// <summary>
    /// Adds the credential of the tool's authentication. The secret is read now, for the execution tenant, and goes only into the
    /// request header: it is not logged, returned or kept. An authentication header replaces a configured header of the same name.
    /// </summary>
    private async ValueTask ApplyAuthenticationAsync(
        HttpRequestMessage request,
        ApiToolRecord tool,
        string tenantId,
        CancellationToken cancellationToken)
    {
        var authentication = tool.Authentication;
        if (authentication is null || authentication.Type == ApiToolAuthenticationType.None)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(authentication.SecretKey))
        {
            throw new InvalidOperationException("The authentication of this API tool does not name a secret.");
        }

        var secrets = _secrets
            ?? throw new InvalidOperationException(
                $"The secret '{authentication.SecretKey}' cannot be resolved because no secret store is configured.");
        var secret = await secrets.ResolveAsync(tenantId, authentication.SecretKey, cancellationToken);
        if (secret.Contains('\r') || secret.Contains('\n'))
        {
            throw new InvalidOperationException(
                $"The secret '{authentication.SecretKey}' contains newline characters, which a header cannot carry.");
        }

        string name;
        string value;
        switch (authentication.Type)
        {
            case ApiToolAuthenticationType.Bearer:
                name = "Authorization";
                value = "Bearer " + secret;
                break;
            case ApiToolAuthenticationType.Basic:
                name = "Authorization";
                value = "Basic " + Convert.ToBase64String(
                    Encoding.UTF8.GetBytes((authentication.Username ?? string.Empty) + ":" + secret));
                break;
            default:
                name = authentication.HeaderName?.Trim() ?? string.Empty;
                value = secret;
                if (name.Length == 0)
                {
                    throw new InvalidOperationException("The API key authentication of this tool does not name a header.");
                }

                break;
        }

        request.Headers.Remove(name);
        if (!request.Headers.TryAddWithoutValidation(name, value))
        {
            request.Content ??= new StringContent(string.Empty);
            request.Content.Headers.Remove(name);
            request.Content.Headers.TryAddWithoutValidation(name, value);
        }
    }

    private async ValueTask<IReadOnlyDictionary<string, string>?> ResolveSecretEnvironmentAsync(
        McpServerRecord server,
        string tenantId,
        IReadOnlyDictionary<string, string>? environment,
        CancellationToken cancellationToken)
    {
        if (server.SecretEnvironmentVariables.Count == 0)
        {
            return environment;
        }

        var secrets = _secrets
            ?? throw new InvalidOperationException(
                $"MCP server '{server.Name}' references secrets but no secret store is configured.");
        var merged = environment is null
            ? new Dictionary<string, string>()
            : new Dictionary<string, string>(environment);
        foreach (var (name, secretKey) in server.SecretEnvironmentVariables)
        {
            merged[name] = await secrets.ResolveAsync(tenantId, secretKey, cancellationToken);
        }

        return merged;
    }

    private async ValueTask<ToolInvocationResult> InvokeMcpAsync(
        McpServerRecord server,
        ToolInvocationContext context,
        CancellationToken cancellationToken)
    {
        EnsureTenant(server.TenantId, context.TenantId);
        if (_credentialMigrator is not null)
        {
            server = await _credentialMigrator.EnsureMcpServerAsync(server, context.TenantId, cancellationToken);
        }

        var tool = server.Tools.FirstOrDefault(candidate =>
            candidate.ExposedName.Equals(
                context.ToolName,
                StringComparison.OrdinalIgnoreCase));
        if (!server.IsEnabled || tool is not { IsEnabled: true })
        {
            throw new InvalidOperationException(
                "The MCP server or tool is disabled.");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken);
        timeout.CancelAfter(_mcpCallTimeout);

        if (McpTransports.IsRemote(server.Transport))
        {
            return await InvokeRemoteMcpAsync(server, tool, context, timeout.Token);
        }

        var resolutionContext = new PlaceholderResolutionContext
        {
            PermissionCeiling = context.PermissionCeiling,
            TenantId = context.TenantId,
            RunId = context.RunId,
            AgentId = AgentId.Create(),
            UserId = context.UserId,
            SessionId = context.SessionId,
            ApprovalGranted = context.ApprovalGranted,
            // Endpoint, header, body and MCP templates are operator-configured; model arguments are rendered after substitution.
            Trust = PlaceholderTrust.OperatorTemplate
        };

        var command = await SubstitutePlaceholdersAsync(server.Command, resolutionContext, cancellationToken);
        var mcpArgs = await SubstitutePlaceholdersAsync(server.Arguments, resolutionContext, cancellationToken);
        var workingDir = await SubstitutePlaceholdersAsync(server.WorkingDirectory, resolutionContext, cancellationToken);
        var environmentVariables = await SubstituteEnvironmentVariablesAsync(
            server.EnvironmentVariables, resolutionContext, cancellationToken);
        environmentVariables = await ResolveSecretEnvironmentAsync(
            server, context.TenantId, environmentVariables, cancellationToken);

        // The executable is checked after substitution, because that is the program that would run.
        if (!_mcpCommandAllowlist.IsAllowed(command))
        {
            throw new InvalidOperationException(
                $"MCP server '{server.Name}' starts a command that is not in the host's allowlist.");
        }

        if (_mcpSessionPool is not null)
        {
            // The session is kept between calls, keyed by tenant, server and how the process was launched (after
            // substitution, so a rotated secret starts a new process).
            var key = new McpSessionKey(
                context.TenantId,
                server.Id,
                LaunchFingerprint(command, mcpArgs, workingDir, environmentVariables));
            await using var lease = await _mcpSessionPool.RentAsync(
                key,
                async token =>
                {
                    var created = new StdioMcpClient(
                        command,
                        mcpArgs,
                        workingDir,
                        environmentVariables,
                        serverName: server.Name);
                    try
                    {
                        await created.InitializeAsync(token);
                        return created;
                    }
                    catch
                    {
                        created.Dispose();
                        throw;
                    }
                },
                timeout.Token);
            try
            {
                return ToResult(
                    context,
                    await lease.Client.CallToolAsync(tool.SourceName, ParseArguments(context.Arguments), IdentityMeta(server, context), timeout.Token));
            }
            catch
            {
                // A call that failed or timed out may have left the server in an unknown state.
                lease.MarkFaulted();
                throw;
            }
        }

        // Diagnostics identify the server by name only: the command line and its
        // arguments can carry substituted secrets.
        using IMcpClient client = new StdioMcpClient(
            command,
            mcpArgs,
            workingDir,
            environmentVariables,
            serverName: server.Name);
        await client.InitializeAsync(timeout.Token);
        return ToResult(
            context,
            await client.CallToolAsync(tool.SourceName, ParseArguments(context.Arguments), IdentityMeta(server, context), timeout.Token));
    }

    /// <summary>
    /// Calls a tool of an <c>http</c> or <c>sse</c> server. The address is checked against the operator policy before a client
    /// exists, so nothing (and no credential) is sent to a host the policy rejects. The session is pooled like a stdio one; the
    /// credential is read per request by the client, so a rotated secret is used by the next request.
    /// </summary>
    private async ValueTask<ToolInvocationResult> InvokeRemoteMcpAsync(
        McpServerRecord server,
        ManagedMcpTool tool,
        ToolInvocationContext context,
        CancellationToken cancellationToken)
    {
        var remote = _mcpRemote
            ?? throw new InvalidOperationException(
                $"MCP server '{server.Name}' is a remote server, but remote MCP servers are not configured on this host.");
        remote.Policy.ValidateConfigured(server.Url);

        async Task<IMcpClient> CreateAsync(CancellationToken token)
        {
            var created = remote.Create(server, context.TenantId, context.UserId);
            try
            {
                await created.InitializeAsync(token);
                return created;
            }
            catch
            {
                created.Dispose();
                throw;
            }
        }

        if (_mcpSessionPool is null)
        {
            using var client = await CreateAsync(cancellationToken);
            return ToResult(
                context,
                await client.CallToolAsync(tool.SourceName, ParseArguments(context.Arguments), IdentityMeta(server, context), cancellationToken));
        }

        // A per-user server gets a session per user, and none without a user: the pooled client carries that user's credential.
        var subject = Mcp.OAuth.McpOAuthTokenService.IsPerUser(server)
            ? Mcp.OAuth.McpOAuthTokenService.SubjectFor(server, context.TenantId, context.UserId)
                ?? throw Mcp.OAuth.McpOAuthAuthorizationRequiredException.For(server, again: false)
            : string.Empty;
        var key = new McpSessionKey(
            context.TenantId, server.Id, await remote.FingerprintAsync(server, context.TenantId, context.UserId, cancellationToken))
        {
            Subject = subject
        };
        await using var lease = await _mcpSessionPool.RentAsync(key, CreateAsync, cancellationToken);
        try
        {
            return ToResult(
                context,
                await lease.Client.CallToolAsync(tool.SourceName, ParseArguments(context.Arguments), IdentityMeta(server, context), cancellationToken));
        }
        catch
        {
            // A call that failed or timed out may have left the session in an unknown state.
            lease.MarkFaulted();
            throw;
        }
    }

    // The identity of the caller, only for a server that asked for it. Ids and the approval only: never a token or a secret.
    private static System.Text.Json.Nodes.JsonObject? IdentityMeta(McpServerRecord server, ToolInvocationContext context)
        => server.SendCallerIdentity
            ? new McpCallIdentity(
                context.TenantId,
                context.UserId,
                context.RunId.Value.ToString(),
                context.RootRunId?.Value.ToString() ?? string.Empty,
                context.SessionId,
                context.ToolUseId)
            {
                ApprovalGranted = context.ApprovalGranted,
                ApprovedBy = context.ApprovedBy ?? string.Empty
            }.ToMeta()
            : null;

    private static ToolInvocationResult ToResult(ToolInvocationContext context, McpToolCallResult result)
        => new(
            context.ToolUseId,
            result.Content?.ToJsonString() ?? "null",
            IsError: result.IsError)
        {
            ErrorCode = result.IsError ? ToolErrorCodes.ToolError : null,
            StructuredContentJson = result.StructuredContent?.ToJsonString()
        };

    // The fingerprint is a hash and is never logged: its inputs can carry substituted secrets.
    private static string LaunchFingerprint(
        string command,
        string arguments,
        string workingDirectory,
        IReadOnlyDictionary<string, string>? environment)
    {
        var text = new StringBuilder()
            .Append(command).Append('\0')
            .Append(arguments).Append('\0')
            .Append(workingDirectory).Append('\0');
        foreach (var (name, value) in (environment ?? new Dictionary<string, string>()).OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            text.Append(name).Append('=').Append(value).Append('\0');
        }

        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    private async ValueTask<string> SubstitutePlaceholdersAsync(
        string? text,
        PlaceholderResolutionContext context,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(text) || _placeholders == null)
        {
            return text ?? string.Empty;
        }

        return await _placeholders.SubstituteAsync(text, context, cancellationToken);
    }

    private async ValueTask<IReadOnlyDictionary<string, string>?> SubstituteEnvironmentVariablesAsync(
        IReadOnlyDictionary<string, string> environmentVariables,
        PlaceholderResolutionContext context,
        CancellationToken cancellationToken)
    {
        if (environmentVariables.Count == 0)
        {
            return null;
        }

        var resolved = new Dictionary<string, string>(environmentVariables.Count);
        foreach (var (key, value) in environmentVariables)
        {
            resolved[key] = await SubstitutePlaceholdersAsync(value, context, cancellationToken);
        }

        return resolved;
    }

    private string BuildApiResponse(HttpResponseMessage response, string content, bool truncated)
    {
        var envelope = new JsonObject
        {
            ["status"] = (int)response.StatusCode,
            ["success"] = response.IsSuccessStatusCode,
            ["contentType"] = response.Content.Headers.ContentType?.ToString(),
        };
        if (truncated)
        {
            envelope["truncated"] = true;
            envelope["truncationNote"] = $"The response was larger than {_maxResponseBytes} bytes and only the first {_maxResponseBytes} bytes are in body, so body may end in the middle of a document. Ask the API for less data (a filter, a smaller page size or a page cursor).";
        }

        envelope["body"] = content;
        return envelope.ToJsonString();
    }

    private static async Task<(string Content, bool Truncated)> ReadBoundedContentAsync(
        HttpContent content,
        int maxResponseBytes,
        CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[8_192];
        int read;
        var truncated = false;
        while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            var remaining = (int)Math.Min(read, maxResponseBytes - buffer.Length);
            if (remaining > 0)
            {
                buffer.Write(chunk, 0, remaining);
            }

            if (remaining < read)
            {
                // Bytes beyond the limit exist: the body is cut, and the result says so.
                truncated = true;
                break;
            }
        }

        var encoding = Encoding.UTF8;
        var charSet = content.Headers.ContentType?.CharSet;
        if (!string.IsNullOrWhiteSpace(charSet))
        {
            try
            {
                encoding = Encoding.GetEncoding(charSet);
            }
            catch (ArgumentException)
            {
                // Malformed/unsupported charset from the endpoint: fall back
                // to UTF-8 rather than failing the whole tool call.
            }
        }

        return (encoding.GetString(buffer.ToArray()), truncated);
    }

    /// <summary>
    /// Blank text and a JSON <c>null</c> (what a provider sends for a tool with no parameters) are an empty object; any other
    /// value that is not an object is refused.
    /// </summary>
    internal static JsonObject ParseArguments(string arguments)
    {
        if (string.IsNullOrWhiteSpace(arguments))
        {
            return new JsonObject();
        }

        var node = JsonNode.Parse(arguments);
        return node is null
            ? new JsonObject()
            : node as JsonObject
                ?? throw new ArgumentException("Tool arguments must form a JSON object.");
    }

    private static void ApplyDefaultsAndValidate(
        IReadOnlyList<ApiToolParameter> parameters,
        JsonObject arguments)
    {
        foreach (var parameter in parameters)
        {
            if (!arguments.TryGetPropertyValue(parameter.Name, out var value)
                || value is null)
            {
                if (parameter.DefaultValue is not null)
                {
                    arguments[parameter.Name] =
                        ApiToolArgumentValues.ParseDefault(parameter);
                    continue;
                }

                if (parameter.IsRequired)
                {
                    throw new ArgumentException(
                        $"The parameter '{parameter.Name}' is required.");
                }

                continue;
            }

            if (!ApiToolArgumentValues.MatchesType(value, parameter.Type))
            {
                throw new ArgumentException(
                    $"The parameter '{parameter.Name}' must be of type '{parameter.Type}'.");
            }
        }
    }

    /// <summary>
    /// The scheme, host, port and userinfo of an API tool are fixed by its template. A model-supplied
    /// argument placed there would redirect the credentialed request to another host, so such a call
    /// is refused before any request is sent. Arguments in the path and query remain allowed.
    /// </summary>
    private static void EnsureArgumentsCannotChangeTheAuthority(string endpointTemplate)
    {
        var schemeSeparator = endpointTemplate.IndexOf("://", StringComparison.Ordinal);
        var prefixStart = schemeSeparator < 0 ? 0 : schemeSeparator + 3;
        var prefixEnd = endpointTemplate.IndexOfAny(['/', '?', '#'], prefixStart);
        var fixedPrefix = prefixEnd < 0
            ? endpointTemplate
            : endpointTemplate[..prefixEnd];
        if (ApiToolTemplate.ContainsPlaceholder(fixedPrefix))
        {
            throw new UnauthorizedAccessException(
                "The endpoint host, port and scheme are fixed by the tool template and cannot be set by tool arguments.");
        }
    }

    // A path argument of "." or ".." is merged by the URI parser (".../items/../public" becomes ".../public"), which would let the
    // model reach a sibling path with the tool's credentials. Encoding leaves dots alone, so such a value is refused.
    private static void EnsurePathArgumentsAreNotDotSegments(string endpointTemplate, JsonObject arguments)
    {
        var schemeSeparator = endpointTemplate.IndexOf("://", StringComparison.Ordinal);
        var pathStart = endpointTemplate.IndexOf('/', schemeSeparator < 0 ? 0 : schemeSeparator + 3);
        if (pathStart < 0)
        {
            return;
        }

        var pathEnd = endpointTemplate.IndexOfAny(['?', '#'], pathStart);
        var path = pathEnd < 0 ? endpointTemplate[pathStart..] : endpointTemplate[pathStart..pathEnd];
        foreach (var name in ApiToolTemplate.PlaceholderNames(path))
        {
            if (arguments.TryGetPropertyValue(name, out var node)
                && node is JsonValue value
                && value.TryGetValue<string>(out var text)
                && text.Trim() is "." or "..")
            {
                throw new ArgumentException($"The parameter '{name}' cannot be '.' or '..' when used in the endpoint path.");
            }
        }
    }

    private static void EnsureTenant(string configured, string invocation)
    {
        if (!configured.Equals(
                invocation,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException(
                "The tool does not belong to the execution tenant.");
        }
    }
}

internal static class ApiToolArgumentValues
{
    public static JsonNode? ParseDefault(ApiToolParameter parameter)
    {
        var value = parameter.DefaultValue
            ?? throw new ArgumentException(
                $"The parameter '{parameter.Name}' has no default value.");
        try
        {
            return parameter.Type.ToLowerInvariant() switch
            {
                "number" => JsonValue.Create(
                    decimal.Parse(value, NumberStyles.Float,
                        CultureInfo.InvariantCulture)),
                "integer" => JsonValue.Create(
                    long.Parse(value, NumberStyles.Integer,
                        CultureInfo.InvariantCulture)),
                "boolean" => JsonValue.Create(bool.Parse(value)),
                "object" => ParseStructured(value, JsonValueKind.Object),
                "array" => ParseStructured(value, JsonValueKind.Array),
                _ => JsonValue.Create(value)
            };
        }
        catch (Exception exception) when (
            exception is FormatException
            or OverflowException
            or JsonException
            or InvalidOperationException)
        {
            throw new ArgumentException(
                $"The default value of parameter '{parameter.Name}' does not match type '{parameter.Type}'.",
                exception);
        }
    }

    public static bool MatchesType(JsonNode value, string type)
    {
        var kind = value.GetValueKind();
        return type.ToLowerInvariant() switch
        {
            "string" => kind == JsonValueKind.String,
            "number" => kind == JsonValueKind.Number,
            "integer" => kind == JsonValueKind.Number
                && value is JsonValue scalar
                && scalar.TryGetValue<long>(out _),
            "boolean" => kind is JsonValueKind.True or JsonValueKind.False,
            "object" => kind == JsonValueKind.Object,
            "array" => kind == JsonValueKind.Array,
            _ => false
        };
    }

    private static JsonNode ParseStructured(
        string value,
        JsonValueKind expectedKind)
    {
        var node = JsonNode.Parse(value)
            ?? throw new JsonException("The default JSON cannot be null.");
        if (node.GetValueKind() != expectedKind)
        {
            throw new JsonException(
                $"Expected a JSON value of type {expectedKind}.");
        }

        return node;
    }
}

internal enum ApiToolValueEncoding
{
    UriComponent,
    FormUrlEncoded,
    Json
}

internal static class ApiToolTemplate
{
    private static readonly Regex PlaceholderPattern = new(
        "{{\\s*([A-Za-z][A-Za-z0-9_]*)\\s*}}",
        RegexOptions.CultureInvariant);

    public static bool ContainsPlaceholder(string text)
        => PlaceholderPattern.IsMatch(text);

    public static IEnumerable<string> PlaceholderNames(string text)
        => PlaceholderPattern.Matches(text).Select(match => match.Groups[1].Value).Distinct(StringComparer.Ordinal);

    public static string RenderEveryPlaceholderAs(string template, string value)
        => PlaceholderPattern.Replace(template, value);

    public static string Render(
        string template,
        JsonObject arguments,
        bool encodeForUri)
        => Render(
            template,
            arguments,
            encodeForUri ? ApiToolValueEncoding.UriComponent : ApiToolValueEncoding.Json);

    /// <summary>
    /// Chooses how argument values are encoded inside a request body from its declared
    /// content type. Form bodies are URL-encoded so a value cannot add or split fields;
    /// everything else is treated as JSON.
    /// </summary>
    public static ApiToolValueEncoding BodyEncodingFor(string? contentType)
    {
        var mediaType = contentType?.Split(';', 2)[0].Trim();
        return string.Equals(mediaType, "application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase)
            ? ApiToolValueEncoding.FormUrlEncoded
            : ApiToolValueEncoding.Json;
    }

    public static string Render(
        string template,
        JsonObject arguments,
        ApiToolValueEncoding encoding)
        => PlaceholderPattern.Replace(template, match =>
        {
            var name = match.Groups[1].Value;
            if (!arguments.TryGetPropertyValue(name, out var node)
                || node is null)
            {
                return string.Empty;
            }

            var text = NodeText(node);
            switch (encoding)
            {
                case ApiToolValueEncoding.UriComponent:
                case ApiToolValueEncoding.FormUrlEncoded:
                    return Uri.EscapeDataString(text);
                default:
                    var insideJsonString = IsInsideJsonString(
                        template,
                        match.Index);
                    return insideJsonString
                        ? JsonEncodedText.Encode(text).ToString()
                        : node.ToJsonString();
            }
        });

    public static string RenderPlain(
        string template,
        JsonObject arguments)
        => PlaceholderPattern.Replace(template, match =>
        {
            var name = match.Groups[1].Value;
            return arguments.TryGetPropertyValue(name, out var node)
                && node is not null
                    ? NodeText(node)
                    : string.Empty;
        });

    private static bool IsInsideJsonString(string template, int index)
    {
        var insideString = false;
        var escaped = false;
        for (var position = 0; position < index; position++)
        {
            var character = template[position];
            if (escaped)
            {
                escaped = false;
                continue;
            }

            if (insideString && character == '\\')
            {
                escaped = true;
                continue;
            }

            if (character == '"')
            {
                insideString = !insideString;
            }
        }

        return insideString;
    }

    private static string NodeText(JsonNode node)
    {
        if (node is JsonValue value
            && value.TryGetValue<string>(out var text))
        {
            return text;
        }

        return node.ToJsonString();
    }
}

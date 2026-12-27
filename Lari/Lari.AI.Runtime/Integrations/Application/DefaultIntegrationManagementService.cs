using Lari.AI.Runtime.Tools.Reflection;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Integrations.Domain;
using Lari.AI.Core.Integrations.Mcp;
using Lari.AI.Core.Integrations.OAuth;
using Lari.AI.Core.Integrations.Ports;
using Lari.AI.Core.Placeholders.Domain;
using Lari.AI.Core.Placeholders.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Secrets.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Integrations;
using Lari.AI.Runtime.Integrations.ManagedApi;
using Lari.AI.Runtime.Integrations.Mcp;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
namespace Lari.AI.Runtime.Integrations.Application;

/// <summary>
/// The default <see cref="IIntegrationManagementService"/>: manages API tools and MCP servers of a tenant in the integration catalog.
/// </summary>
public sealed class DefaultIntegrationManagementService
    : IIntegrationManagementService
{
    // The server error is shown on the admin screen and stored with the definition.
    private const int MaxLastErrorChars = 2_000;

    private static readonly Regex ParameterNamePattern = new(
        "^[A-Za-z][A-Za-z0-9_]*$",
        RegexOptions.CultureInvariant);
    private static readonly Regex PlaceholderPattern = new(
        "{{\\s*([A-Za-z][A-Za-z0-9_]*)\\s*}}",
        RegexOptions.CultureInvariant);
    private static readonly Regex SystemPlaceholderPattern = new(
        "\\$\\{\\{\\s*([A-Za-z][A-Za-z0-9_]*)\\s*\\}\\}",
        RegexOptions.CultureInvariant);
    private readonly IIntegrationCatalogStore _catalog;
    private readonly IPlaceholderTextSubstitutionService? _placeholders;
    private readonly McpCommandAllowlist _mcpCommandAllowlist;
    private readonly bool _hasCommandAllowlist;

    private static readonly Regex HeaderNamePattern = new(
        "^[!#$%&'*+\\-.^_`|~0-9A-Za-z]+$",
        RegexOptions.CultureInvariant);
    private static readonly Regex EnvironmentNamePattern = new(
        "^[A-Za-z_][A-Za-z0-9_]*$",
        RegexOptions.CultureInvariant);
    private readonly IntegrationSecrets? _secrets;
    private readonly IntegrationCredentialMigrator? _credentialMigrator;
    private readonly McpRemoteClientFactory? _mcpRemote;
    private readonly Lari.AI.Runtime.Integrations.Mcp.OAuth.McpOAuthFlowService? _mcpOAuth;

    /// <summary>Creates the service over the catalog; the other dependencies are optional.</summary>
    public DefaultIntegrationManagementService(
        IIntegrationCatalogStore catalog,
        IPlaceholderTextSubstitutionService? placeholders = null,
        McpCommandAllowlist? mcpCommandAllowlist = null,
        IntegrationSecrets? secrets = null,
        IntegrationCredentialMigrator? credentialMigrator = null,
        McpRemoteClientFactory? mcpRemote = null,
        Lari.AI.Runtime.Integrations.Mcp.OAuth.McpOAuthFlowService? mcpOAuth = null)
    {
        _mcpRemote = mcpRemote;
        _mcpOAuth = mcpOAuth;
        _secrets = secrets;
        _credentialMigrator = credentialMigrator;
        _catalog = catalog;
        _placeholders = placeholders;
        _hasCommandAllowlist = mcpCommandAllowlist is not null;
        _mcpCommandAllowlist = mcpCommandAllowlist ?? McpCommandAllowlist.Empty;
    }

    /// <inheritdoc />
    public async ValueTask<ApiToolRecord> CreateApiToolAsync(
        string tenantId,
        SaveApiToolCommand command,
        CancellationToken cancellationToken = default)
    {
        ValidateApiTool(command);
        await ValidateAuthenticationAsync(tenantId, command.Authentication, cancellationToken);
        var existing = await _catalog.ListApiToolsAsync(
            tenantId,
            cancellationToken);
        if (existing.Any(tool =>
                tool.Name.Equals(
                    command.Name.Trim(),
                    StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException(
                "An API tool with this name already exists.");
        }

        var id = Guid.CreateVersion7();
        var now = DateTimeOffset.UtcNow;
        var tool = CreateApiRecord(
            id,
            NormalizeTenant(tenantId),
            BuildExposedName("api", command.Name, id),
            command,
            now,
            now) with
        {
            Authentication = NormalizeAuthentication(command.Authentication)
        };
        await _catalog.UpsertApiToolAsync(tool, cancellationToken);
        return tool;
    }

    /// <inheritdoc />
    public async ValueTask<ApiToolRecord?> UpdateApiToolAsync(
        Guid id,
        string tenantId,
        SaveApiToolCommand command,
        CancellationToken cancellationToken = default)
    {
        ValidateApiTool(command);
        await ValidateAuthenticationAsync(tenantId, command.Authentication, cancellationToken);
        var existing = await _catalog.GetApiToolAsync(
            id,
            tenantId,
            cancellationToken);
        if (existing is null)
        {
            return null;
        }

        if (_credentialMigrator is not null)
        {
            existing = await _credentialMigrator.EnsureApiToolAsync(existing, tenantId, cancellationToken);
        }

        // Admin responses mask header values (they can carry credentials).
        // If a header value still equals its own mask, the admin left it
        // untouched while editing, so keep the real stored value instead of
        // persisting the mask over the secret.
        command = command with
        {
            Headers = ApiToolHeaderMasking.ReconcileMaskedHeaders(
                command.Headers ?? new Dictionary<string, string>(),
                existing.Headers)
        };

        var duplicate = (await _catalog.ListApiToolsAsync(
                tenantId,
                cancellationToken))
            .Any(tool =>
                tool.Id != id
                && tool.Name.Equals(
                    command.Name.Trim(),
                    StringComparison.OrdinalIgnoreCase));
        if (duplicate)
        {
            throw new InvalidOperationException(
                "An API tool with this name already exists.");
        }

        var updated = CreateApiRecord(
            existing.Id,
            existing.TenantId,
            existing.ExposedName,
            command,
            existing.CreatedAt,
            DateTimeOffset.UtcNow) with
        {
            // No authentication in the request keeps the stored one, so a client that does not know the field cannot drop it.
            Authentication = command.Authentication is null
                ? existing.Authentication
                : NormalizeAuthentication(command.Authentication),
            // No role list keeps the stored roles; an explicit empty one removes them.
            RequiredRoles = command.RequiredRoles is null
                ? existing.RequiredRoles
                : NormalizeList(command.RequiredRoles),
            // No permission list keeps the stored choice; an explicit empty one opens the tool.
            RequiredPermissions = command.RequiredPermissions is null
                ? existing.RequiredPermissions
                : NormalizeList(command.RequiredPermissions),
            NoPermissionRequired = command.RequiredPermissions is null
                ? existing.NoPermissionRequired
                : command.RequiredPermissions.Count == 0,
            // Likewise for the activity label: no annotation keeps the stored one, an empty or blank one clears it.
            Annotation = command.Annotation is null
                ? ToolAnnotationRules.Validate(
                    existing.Annotation,
                    NormalizeParameters(command.Parameters).Select(parameter => parameter.Name))
                : ToolAnnotationRules.Normalize(command.Annotation),
            // Likewise for the execution mode: omitted keeps the stored one.
            ExecutionMode = command.ExecutionMode ?? existing.ExecutionMode
        };
        await _catalog.UpsertApiToolAsync(updated, cancellationToken);
        return updated;
    }

    // Refused when saved, not when first used. A command written with a placeholder is only known at run time, and is checked there.
    private void EnsureTheHostStarts(string command)
    {
        if (!_hasCommandAllowlist
            || command.Contains("{{", StringComparison.Ordinal)
            || _mcpCommandAllowlist.IsAllowed(command.Trim()))
        {
            return;
        }

        throw new ArgumentException(
            $"This host does not start the command '{command.Trim()}', so the MCP server would never run. The host operator allows commands in Integrations:Mcp:AllowedCommands.");
    }

    /// <inheritdoc />
    public async ValueTask<McpServerRecord> CreateMcpServerAsync(
        string tenantId,
        SaveMcpServerCommand command,
        CancellationToken cancellationToken = default)
    {
        var transport = await ValidateMcpServerAsync(tenantId, command, cancellationToken);
        var remote = McpTransports.IsRemote(transport);
        var existing = await _catalog.ListMcpServersAsync(
            tenantId,
            cancellationToken);
        if (existing.Any(server =>
                server.Name.Equals(
                    command.Name.Trim(),
                    StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException(
                "An MCP server with this name already exists.");
        }

        if (!remote)
        {
            EnsureTheHostStarts(command.Command);
        }

        var now = DateTimeOffset.UtcNow;
        var server = new McpServerRecord(
            Guid.CreateVersion7(),
            NormalizeTenant(tenantId),
            command.Name.Trim(),
            remote ? string.Empty : command.Command.Trim(),
            remote ? string.Empty : command.Arguments?.Trim() ?? string.Empty,
            remote ? null : NormalizeOptional(command.WorkingDirectory),
            command.IsEnabled,
            [],
            "NotDiscovered",
            null,
            null,
            now,
            now)
        {
            Transport = transport,
            Url = remote ? command.Url!.Trim() : null,
            Authentication = remote ? NormalizeAuthentication(command.Authentication) : null,
            OAuth = remote ? NormalizeOAuth(command.OAuth) : null,
            SendCallerIdentity = command.SendCallerIdentity ?? false,
            EnvironmentVariables = remote ? new Dictionary<string, string>() : NormalizeEnvironmentVariables(command.EnvironmentVariables),
            SecretEnvironmentVariables = remote ? new Dictionary<string, string>() : NormalizeSecretEnvironment(command.SecretEnvironmentVariables)
        };
        await _catalog.UpsertMcpServerAsync(server, cancellationToken);
        return server;
    }

    /// <inheritdoc />
    public async ValueTask<McpServerRecord?> UpdateMcpServerAsync(
        Guid id,
        string tenantId,
        SaveMcpServerCommand command,
        CancellationToken cancellationToken = default)
    {
        var transport = await ValidateMcpServerAsync(tenantId, command, cancellationToken);
        var remote = McpTransports.IsRemote(transport);
        var existing = await _catalog.GetMcpServerAsync(
            id,
            tenantId,
            cancellationToken);
        if (existing is null)
        {
            return null;
        }

        if (_credentialMigrator is not null)
        {
            existing = await _credentialMigrator.EnsureMcpServerAsync(existing, tenantId, cancellationToken);
        }

        // Admin responses mask environment variable values (they can carry
        // credentials, same as ApiToolRecord.Headers). If a value still
        // equals its own mask, the admin left it untouched while editing, so
        // keep the real stored value instead of persisting the mask over it.
        if (!remote)
        {
            command = command with
            {
                EnvironmentVariables = McpEnvironmentVariableMasking.ReconcileMasked(
                    NormalizeEnvironmentVariables(command.EnvironmentVariables),
                    existing.EnvironmentVariables)
            };
        }

        var duplicate = (await _catalog.ListMcpServersAsync(
                tenantId,
                cancellationToken))
            .Any(server =>
                server.Id != id
                && server.Name.Equals(
                    command.Name.Trim(),
                    StringComparison.OrdinalIgnoreCase));
        if (duplicate)
        {
            throw new InvalidOperationException(
                "An MCP server with this name already exists.");
        }

        // A server whose command left the allowlist can still be disabled; it cannot be saved as one that would run.
        if (!remote && (command.IsEnabled || !string.Equals(existing.Command, command.Command.Trim(), StringComparison.Ordinal)))
        {
            EnsureTheHostStarts(command.Command);
        }

        var newCommand = remote ? string.Empty : command.Command.Trim();
        var newArguments = remote ? string.Empty : command.Arguments?.Trim() ?? string.Empty;
        var newWorkingDirectory = remote ? null : NormalizeOptional(command.WorkingDirectory);
        var newUrl = remote ? command.Url!.Trim() : null;
        // No authentication and no OAuth block in the request keeps the stored ones. An OAuth block replaces the authentication; an
        // authentication (a None type clears it) replaces the OAuth block.
        var newOAuth = !remote
            ? null
            : command.OAuth is not null
                // A request that does not name the connection mode keeps it: changing it deletes every token of the server.
                ? NormalizeOAuth(command.OAuth with { ConnectionMode = command.OAuth.ConnectionMode ?? existing.OAuth?.ConnectionMode })
                : command.Authentication is not null ? null : existing.OAuth;
        var newAuthentication = !remote || command.OAuth is not null
            ? null
            : command.Authentication is null
                ? existing.Authentication
                : NormalizeAuthentication(command.Authentication);
        var oauthLost = existing.OAuth is not null
            && (newOAuth != existing.OAuth
                || !string.Equals(McpTransports.Normalize(existing.Transport), transport, StringComparison.Ordinal)
                || !string.Equals(existing.Url, newUrl, StringComparison.Ordinal));
        var connectionChanged =
            !existing.Command.Equals(newCommand, StringComparison.Ordinal)
            || !existing.Arguments.Equals(newArguments, StringComparison.Ordinal)
            || !string.Equals(existing.WorkingDirectory, newWorkingDirectory, StringComparison.Ordinal)
            || !string.Equals(McpTransports.Normalize(existing.Transport), transport, StringComparison.Ordinal)
            || !string.Equals(existing.Url, newUrl, StringComparison.Ordinal)
            || existing.Authentication != newAuthentication
            || existing.OAuth != newOAuth;
        if (oauthLost && _mcpOAuth is not null)
        {
            // A token is bound to the resource and the client it was issued for: revoke it (best effort) and delete it.
            await _mcpOAuth.CleanupServerAsync(tenantId, null, existing, cancellationToken);
        }

        var updated = existing with
        {
            Name = command.Name.Trim(),
            Command = newCommand,
            Arguments = newArguments,
            WorkingDirectory = newWorkingDirectory,
            IsEnabled = command.IsEnabled,
            Transport = transport,
            Url = newUrl,
            Authentication = newAuthentication,
            OAuth = newOAuth,
            SendCallerIdentity = command.SendCallerIdentity ?? existing.SendCallerIdentity,
            EnvironmentVariables = remote ? new Dictionary<string, string>() : NormalizeEnvironmentVariables(command.EnvironmentVariables),
            // No references in the request keeps the stored ones; an empty map clears them.
            SecretEnvironmentVariables = remote
                ? new Dictionary<string, string>()
                : command.SecretEnvironmentVariables is null
                    ? existing.SecretEnvironmentVariables
                    : NormalizeSecretEnvironment(command.SecretEnvironmentVariables),
            Tools = connectionChanged ? [] : existing.Tools,
            Status = connectionChanged ? "NotDiscovered" : existing.Status,
            LastError = connectionChanged ? null : existing.LastError,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        await _catalog.UpsertMcpServerAsync(updated, cancellationToken);
        return updated;
    }

    /// <inheritdoc />
    public ValueTask<McpServerRecord> DiscoverMcpToolsAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default)
        => DiscoverMcpToolsAsync(id, tenantId, null, cancellationToken);

    /// <inheritdoc />
    public async ValueTask<McpServerRecord> DiscoverMcpToolsAsync(
        Guid id,
        string tenantId,
        string? userId,
        CancellationToken cancellationToken)
    {
        var server = await _catalog.GetMcpServerAsync(
            id,
            tenantId,
            cancellationToken)
            ?? throw new KeyNotFoundException("MCP server not found.");
        if (_credentialMigrator is not null)
        {
            server = await _credentialMigrator.EnsureMcpServerAsync(server, tenantId, cancellationToken);
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));

            var discovered = McpTransports.IsRemote(server.Transport)
                ? await DiscoverRemoteToolsAsync(server, tenantId, userId, timeout.Token)
                : await DiscoverStdioToolsAsync(server, tenantId, timeout.Token);
            var previous = server.Tools.ToDictionary(
                tool => tool.SourceName,
                StringComparer.OrdinalIgnoreCase);
            var tools = discovered.Select(tool =>
            {
                previous.TryGetValue(tool.Name, out var current);
                return new ManagedMcpTool(
                    tool.Name,
                    current?.ExposedName
                        ?? BuildExposedName(
                            $"mcp_{Slug(server.Name)}",
                            tool.Name,
                            server.Id,
                            includeNameHash: true),
                    tool.Description ?? tool.Name,
                    tool.InputSchema?.ToJsonString() ?? "{}",
                    SummariseParameters(tool),
                    current?.IsEnabled ?? false,
                    current?.Risk ?? ToolRisk.Privileged,
                    current?.RequiresApproval ?? true,
                    current?.RequiredRoles ?? [],
                    current?.RequiredPermissions
                        ?? [LariPermissions.ToolsExecute])
                {
                    NoPermissionRequired = current?.NoPermissionRequired ?? false,
                    // An admin-set activity label survives re-discovery, like the overrides above.
                    Annotation = current?.Annotation,
                    ExecutionMode = current?.ExecutionMode ?? ToolExecutionMode.Inline
                };
            }).ToArray();
            var ready = server with
            {
                Tools = tools,
                Status = "Ready",
                LastError = null,
                LastDiscoveredAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            await _catalog.UpsertMcpServerAsync(ready, cancellationToken);
            return ready;
        }
        // A caller that went away says nothing about the server: nothing is recorded.
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            var failed = server with
            {
                Status = "Error",
                LastError = exception.Message.Length <= MaxLastErrorChars ? exception.Message : exception.Message[..MaxLastErrorChars],
                UpdatedAt = DateTimeOffset.UtcNow
            };
            await _catalog.UpsertMcpServerAsync(
                failed,
                CancellationToken.None);
            throw;
        }
    }

    // The address is checked against the operator policy before a client exists; the credential is read per request, after that.
    private async Task<IReadOnlyList<McpTool>> DiscoverRemoteToolsAsync(
        McpServerRecord server,
        string tenantId,
        string? userId,
        CancellationToken cancellationToken)
    {
        var remote = _mcpRemote
            ?? throw new InvalidOperationException(
                $"MCP server '{server.Name}' is a remote server, but remote MCP servers are not configured on this host.");
        remote.Policy.ValidateConfigured(server.Url);
        using var client = remote.Create(server, tenantId, userId);
        await client.InitializeAsync(cancellationToken);
        return await client.ListToolsAsync(cancellationToken);
    }

    private async Task<IReadOnlyList<McpTool>> DiscoverStdioToolsAsync(
        McpServerRecord server,
        string tenantId,
        CancellationToken cancellationToken)
    {
        // Command/Arguments/WorkingDirectory/EnvironmentVariables may
        // reference secrets via ${{secret:key}}; without
        // this, discovery launches the literal placeholder text instead
        // of the resolved value while ManagedToolInvoker.InvokeMcpAsync
        // (the actual tool-call path) substitutes correctly — silently
        // inconsistent behavior that pressures admins into storing raw
        // secrets instead of placeholders just to make discovery work.
        var resolutionContext = new PlaceholderResolutionContext
        {
            TenantId = tenantId,
            RunId = AgentRunId.Create(),
            AgentId = AgentId.Create(),
            Trust = PlaceholderTrust.OperatorTemplate
        };
        var command = await SubstituteAsync(server.Command, resolutionContext, cancellationToken);
        var arguments = await SubstituteAsync(server.Arguments, resolutionContext, cancellationToken);
        var workingDirectory = await SubstituteAsync(server.WorkingDirectory, resolutionContext, cancellationToken);
        var environmentVariables = new Dictionary<string, string>(server.EnvironmentVariables.Count);
        foreach (var (key, value) in server.EnvironmentVariables)
        {
            environmentVariables[key] = await SubstituteAsync(value, resolutionContext, cancellationToken);
        }

        // Referenced secrets are read only now, for the process that is about to start.
        foreach (var (name, secretKey) in server.SecretEnvironmentVariables)
        {
            if (_secrets is null)
            {
                throw new InvalidOperationException(
                    $"MCP server '{server.Name}' references secrets but no secret store is configured.");
            }

            environmentVariables[name] = await _secrets.ResolveAsync(tenantId, secretKey, cancellationToken);
        }

        if (!_mcpCommandAllowlist.IsAllowed(command))
        {
            throw new InvalidOperationException(
                $"MCP server '{server.Name}' starts a command that is not in the host's allowlist.");
        }

        using IMcpClient client = new StdioMcpClient(
            command,
            arguments,
            workingDirectory,
            environmentVariables);
        await client.InitializeAsync(cancellationToken);
        return await client.ListToolsAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<McpServerRecord?> UpdateMcpToolAsync(
        Guid serverId,
        string exposedToolName,
        string tenantId,
        UpdateManagedMcpToolCommand command,
        CancellationToken cancellationToken = default)
    {
        var server = await _catalog.GetMcpServerAsync(
            serverId,
            tenantId,
            cancellationToken);
        if (server is null)
        {
            return null;
        }

        var annotation = ToolAnnotationRules.Validate(command.Annotation, null);
        var found = false;
        var tools = server.Tools.Select(tool =>
        {
            if (!tool.ExposedName.Equals(
                    exposedToolName,
                    StringComparison.OrdinalIgnoreCase))
            {
                return tool;
            }

            found = true;
            return tool with
            {
                IsEnabled = command.IsEnabled,
                Risk = command.Risk,
                RequiresApproval = command.RequiresApproval,
                // No role list keeps the stored roles; an explicit empty one removes them.
                RequiredRoles = command.RequiredRoles is null
                    ? tool.RequiredRoles
                    : NormalizeList(command.RequiredRoles),
                // No list keeps the stored choice; an explicit empty one opens the tool.
                RequiredPermissions = command.RequiredPermissions is null
                    ? tool.RequiredPermissions
                    : NormalizeList(command.RequiredPermissions),
                NoPermissionRequired = command.RequiredPermissions is null
                    ? tool.NoPermissionRequired
                    : command.RequiredPermissions.Count == 0,
                // No annotation keeps the stored label; an empty or blank one clears it.
                Annotation = command.Annotation is null ? tool.Annotation : annotation,
                ExecutionMode = command.ExecutionMode ?? tool.ExecutionMode
            };
        }).ToArray();
        if (!found)
        {
            throw new KeyNotFoundException("MCP tool not found.");
        }

        var updated = server with
        {
            Tools = tools,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        await _catalog.UpsertMcpServerAsync(updated, cancellationToken);
        return updated;
    }

    private static McpOAuthSettings? NormalizeOAuth(McpOAuthSettings? settings)
    {
        if (settings is null)
        {
            return null;
        }

        var clientId = NormalizeOptional(settings.ClientId);
        var secretKey = NormalizeOptional(settings.ClientSecretKey);
        var scopes = NormalizeOptional(settings.Scopes);
        if ((clientId?.Length ?? 0) > 512 || (scopes?.Length ?? 0) > 1024
            || (clientId?.Any(char.IsControl) ?? false) || (scopes?.Any(char.IsControl) ?? false))
        {
            throw new ArgumentException("The OAuth client id or scopes are too long or contain control characters.");
        }

        return new McpOAuthSettings(
            clientId,
            clientId is null ? null : secretKey,
            scopes,
            clientId is null ? McpOAuthRegistrationMode.Auto : McpOAuthRegistrationMode.PreRegistered)
        {
            // The default is stored as null, as records saved before the member existed read.
            ConnectionMode = settings.ConnectionMode switch
            {
                null or McpOAuthConnectionMode.Tenant => null,
                McpOAuthConnectionMode.User => McpOAuthConnectionMode.User,
                _ => throw new ArgumentException("The OAuth connection mode must be 'tenant' or 'user'.")
            }
        };
    }

    private static ApiToolAuthentication? NormalizeAuthentication(ApiToolAuthentication? authentication)
        => authentication is null || authentication.Type == ApiToolAuthenticationType.None
            ? null
            : authentication with
            {
                SecretKey = authentication.SecretKey?.Trim(),
                HeaderName = authentication.Type == ApiToolAuthenticationType.ApiKey
                    ? authentication.HeaderName?.Trim()
                    : null,
                Username = authentication.Type == ApiToolAuthenticationType.Basic
                    ? authentication.Username?.Trim()
                    : null
            };

    private async ValueTask ValidateAuthenticationAsync(
        string tenantId,
        ApiToolAuthentication? authentication,
        CancellationToken cancellationToken)
    {
        var normalized = NormalizeAuthentication(authentication);
        if (normalized is null)
        {
            return;
        }

        if (!Enum.IsDefined(normalized.Type))
        {
            throw new ArgumentException("The authentication type is not supported.");
        }

        if (normalized.Type == ApiToolAuthenticationType.ApiKey)
        {
            if (string.IsNullOrEmpty(normalized.HeaderName) || !HeaderNamePattern.IsMatch(normalized.HeaderName))
            {
                throw new ArgumentException("API key authentication needs a valid header name.");
            }

            if (normalized.HeaderName is var name
                && (name.Equals("Host", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Connection", StringComparison.OrdinalIgnoreCase)))
            {
                throw new ArgumentException($"The header '{name}' cannot be used for authentication.");
            }
        }

        if (normalized.Type == ApiToolAuthenticationType.Basic
            && (string.IsNullOrEmpty(normalized.Username)
                || normalized.Username.Contains(':')
                || normalized.Username.Contains('\r')
                || normalized.Username.Contains('\n')))
        {
            throw new ArgumentException("Basic authentication needs a user name without a colon or line breaks.");
        }

        await EnsureSecretExistsAsync(tenantId, normalized.SecretKey, cancellationToken);
    }

    private async ValueTask EnsureSecretExistsAsync(string tenantId, string? key, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("Choose the secret that holds the credential.");
        }

        if (McpOAuthSecretKeys.IsReserved(key))
        {
            throw new ArgumentException("That secret key is reserved for OAuth connections of MCP servers and cannot be chosen.");
        }

        if (_secrets is null || !_secrets.IsAvailable)
        {
            throw new InvalidOperationException(
                "Secret references need the secrets store, which is not configured on this host.");
        }

        if (!await _secrets.ExistsAsync(tenantId, key, cancellationToken))
        {
            throw new ArgumentException(
                $"The secret '{key}' does not exist for this tenant. Create it in Secrets first.");
        }
    }

    private async ValueTask ValidateSecretEnvironmentAsync(
        string tenantId,
        SaveMcpServerCommand command,
        CancellationToken cancellationToken)
    {
        var references = NormalizeSecretEnvironment(command.SecretEnvironmentVariables);
        var plain = NormalizeEnvironmentVariables(command.EnvironmentVariables);
        foreach (var (name, key) in references)
        {
            if (!EnvironmentNamePattern.IsMatch(name))
            {
                throw new ArgumentException(
                    $"The environment variable name '{name}' must start with a letter or underscore and contain only letters, numbers and underscores.");
            }

            if (plain.ContainsKey(name))
            {
                throw new ArgumentException(
                    $"The environment variable '{name}' is set both as a value and as a secret reference.");
            }

            await EnsureSecretExistsAsync(tenantId, key, cancellationToken);
        }
    }

    private static IReadOnlyDictionary<string, string> NormalizeSecretEnvironment(
        IReadOnlyDictionary<string, string>? references)
        => (references ?? new Dictionary<string, string>())
            .Where(reference => !string.IsNullOrWhiteSpace(reference.Key))
            .ToDictionary(
                reference => reference.Key.Trim(),
                reference => reference.Value?.Trim() ?? string.Empty);

    private static ApiToolRecord CreateApiRecord(
        Guid id,
        string tenantId,
        string exposedName,
        SaveApiToolCommand command,
        DateTimeOffset createdAt,
        DateTimeOffset updatedAt)
        => new(
            id,
            tenantId,
            command.Name.Trim(),
            exposedName,
            command.Description.Trim(),
            command.HttpMethod.Trim().ToUpperInvariant(),
            command.EndpointTemplate.Trim(),
            NormalizeOptional(command.BodyTemplate),
            string.IsNullOrWhiteSpace(command.ContentType)
                ? "application/json"
                : command.ContentType.Trim(),
            NormalizeHeaders(command.Headers),
            NormalizeParameters(command.Parameters),
            command.IsEnabled,
            command.Risk,
            command.RequiresApproval,
            NormalizeList(command.RequiredRoles),
            NormalizeList(command.RequiredPermissions),
            Math.Clamp(command.TimeoutSeconds, 1, 120),
            createdAt,
            updatedAt)
        {
            NoPermissionRequired = command.RequiredPermissions is { Count: 0 },
            // Validated against the parameters in ValidateApiTool; blank means none.
            Annotation = ToolAnnotationRules.Normalize(command.Annotation),
            ExecutionMode = command.ExecutionMode ?? ToolExecutionMode.Inline
        };

    private static void ValidateApiTool(SaveApiToolCommand command)
    {
        if (string.IsNullOrWhiteSpace(command.Name)
            || string.IsNullOrWhiteSpace(command.Description)
            || string.IsNullOrWhiteSpace(command.HttpMethod)
            || string.IsNullOrWhiteSpace(command.EndpointTemplate))
        {
            throw new ArgumentException(
                "Tool name and description are required.");
        }

        var method = command.HttpMethod.Trim().ToUpperInvariant();
        if (method is not ("GET" or "POST" or "PUT" or "PATCH"
            or "DELETE" or "HEAD"))
        {
            throw new ArgumentException("Unsupported HTTP method.");
        }

        try
        {
            MediaTypeHeaderValue.Parse(
                string.IsNullOrWhiteSpace(command.ContentType)
                    ? "application/json"
                    : command.ContentType);
        }
        catch (FormatException exception)
        {
            throw new ArgumentException(
                "The provided content type is invalid.",
                exception);
        }

        var headers = NormalizeHeaders(command.Headers);
        var forbiddenHeader = headers.FirstOrDefault(header =>
            header.Key.Equals("Host", StringComparison.OrdinalIgnoreCase)
            || header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
            || header.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
            || header.Key.Equals("Connection", StringComparison.OrdinalIgnoreCase)
            || header.Value.Contains('\r')
            || header.Value.Contains('\n'));
        if (!string.IsNullOrEmpty(forbiddenHeader.Key))
        {
            throw new ArgumentException(
                $"The header '{forbiddenHeader.Key}' cannot be configured.");
        }

        var parameters = NormalizeParameters(command.Parameters);
        if (parameters.Any(parameter =>
                !ParameterNamePattern.IsMatch(parameter.Name)))
        {
            throw new ArgumentException(
                "Parameters must start with a letter and contain only letters, numbers, and underscores.");
        }

        if (parameters.Select(parameter => parameter.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count() != parameters.Count)
        {
            throw new ArgumentException("There are duplicate parameters.");
        }

        var supportedTypes = new HashSet<string>(
            ["string", "number", "integer", "boolean", "object", "array"],
            StringComparer.OrdinalIgnoreCase);
        var unsupported = parameters.FirstOrDefault(parameter =>
            !supportedTypes.Contains(parameter.Type));
        if (unsupported is not null)
        {
            throw new ArgumentException(
                $"The type '{unsupported.Type}' of parameter '{unsupported.Name}' is not supported.");
        }

        ToolAnnotationRules.Validate(command.Annotation, parameters.Select(parameter => parameter.Name));

        var sampleArguments = new JsonObject();
        foreach (var parameter in parameters)
        {
            if (parameter.DefaultValue is not null)
            {
                ApiToolArgumentValues.ParseDefault(parameter);
            }

            sampleArguments[parameter.Name] = parameter.Type.ToLowerInvariant()
                switch
            {
                "number" or "integer" => 1,
                "boolean" => true,
                _ => "sample"
            };
        }

        var renderedEndpoint = ApiToolTemplate.Render(
            PrepareTemplateForValidation(command.EndpointTemplate),
            sampleArguments,
            encodeForUri: true);
        if (!Uri.TryCreate(
                renderedEndpoint,
                UriKind.Absolute,
                out var endpoint)
            || endpoint.Scheme is not ("http" or "https"))
        {
            throw new ArgumentException(
                "The endpoint must be an absolute HTTP or HTTPS URL.");
        }

        var available = parameters
            .Select(parameter => parameter.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var templates = new List<string>
        {
            command.EndpointTemplate,
            command.BodyTemplate ?? string.Empty
        };
        templates.AddRange(headers.Values);
        var unknown = templates
            .SelectMany(template => PlaceholderPattern.Matches(template)
                .Select(match => match.Groups[1].Value))
            .FirstOrDefault(name =>
                !available.Contains(name)
                && !PlaceholderValidation.ReservedSystemNames.Contains(name));
        if (unknown is not null)
        {
            throw new ArgumentException(
                $"The template uses the undeclared parameter '{unknown}'.");
        }

        if (!string.IsNullOrWhiteSpace(command.BodyTemplate))
        {
            var renderedBody = ApiToolTemplate.Render(
                PrepareTemplateForValidation(command.BodyTemplate),
                sampleArguments,
                encodeForUri: false);
            try
            {
                JsonNode.Parse(renderedBody);
            }
            catch (Exception exception)
            {
                throw new ArgumentException(
                    "The body must be a valid JSON template.",
                    exception);
            }
        }

        var secretFields = new List<(string Field, string? Value)>
        {
            ("endpointTemplate", command.EndpointTemplate),
            ("bodyTemplate", command.BodyTemplate)
        };
        secretFields.AddRange(headers.Select(header =>
            ($"headers.{header.Key}", (string?)header.Value)));
        PlaintextSecretDetector.EnsureNoPlaintextSecrets(secretFields);
    }

    private static string PrepareTemplateForValidation(string template) =>
        SystemPlaceholderPattern.Replace(template, match =>
            match.Groups[1].Value.ToLowerInvariant() switch
            {
                "userid" => "user-1",
                "sessionid" => "session-1",
                "tenantid" => "tenant-a",
                "runid" => Guid.Empty.ToString(),
                "agentid" => Guid.Empty.ToString(),
                "agentname" => "agent",
                "approvalgranted" => "true",
                "utcnow" => "2026-01-01T00:00:00.0000000+00:00",
                "date" => "2026-01-01",
                "time" => "00:00:00",
                _ => match.Value
            });

    /// <summary>
    /// Validates a server definition for its transport and returns the normalized transport. A stdio server needs a command and
    /// takes no URL or authentication. An http or sse server needs a URL that passes the operator policy and takes no command,
    /// arguments, working directory or environment; its authentication is a bearer or API key header from an existing secret.
    /// </summary>
    private async ValueTask<string> ValidateMcpServerAsync(
        string tenantId,
        SaveMcpServerCommand command,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(command.Name))
        {
            throw new ArgumentException("MCP server name is required.");
        }

        if (!McpTransports.IsImplemented(command.Transport))
        {
            throw new ArgumentException(
                $"The transport '{command.Transport}' is not supported. Use '{McpTransports.Stdio}', '{McpTransports.Http}' or '{McpTransports.Sse}'.");
        }

        var transport = McpTransports.Normalize(command.Transport);
        if (McpTransports.IsRemote(transport))
        {
            if (!string.IsNullOrWhiteSpace(command.Command) || !string.IsNullOrWhiteSpace(command.Arguments))
            {
                throw new ArgumentException(
                    $"An '{transport}' MCP server is reached by URL and takes no command or arguments. Remove them or use the stdio transport.");
            }

            if (!string.IsNullOrWhiteSpace(command.WorkingDirectory)
                || command.EnvironmentVariables is { Count: > 0 }
                || command.SecretEnvironmentVariables is { Count: > 0 })
            {
                throw new ArgumentException(
                    $"An '{transport}' MCP server starts no process, so it takes no working directory or environment variables.");
            }

            if (string.IsNullOrWhiteSpace(command.Url))
            {
                throw new ArgumentException($"An '{transport}' MCP server needs a URL.");
            }

            PlaintextSecretDetector.EnsureNoPlaintextSecrets([("url", command.Url)]);
            var remote = _mcpRemote ?? new McpRemoteClientFactory(new McpRemoteOptions());
            remote.ValidateDefinition(command.Url, command.Authentication);
            if (NormalizeAuthentication(command.Authentication) is { } authentication)
            {
                await EnsureSecretExistsAsync(tenantId, authentication.SecretKey, cancellationToken);
            }

            if (command.OAuth is not null)
            {
                if (!remote.Policy.Options.OAuth.Enabled)
                {
                    throw new ArgumentException(
                        $"OAuth sign-in is not enabled on this host. The host operator must set {Mcp.OAuth.McpOAuthOptions.ConfigurationSection}:Enabled.");
                }

                if (NormalizeAuthentication(command.Authentication) is not null)
                {
                    throw new ArgumentException("An MCP server uses either OAuth sign-in or a bearer or API key authentication, not both.");
                }

                var settings = NormalizeOAuth(command.OAuth)!;
                if (!string.IsNullOrEmpty(settings.ClientSecretKey))
                {
                    if (string.IsNullOrEmpty(settings.ClientId))
                    {
                        throw new ArgumentException("A client secret needs the client id it belongs to.");
                    }

                    await EnsureSecretExistsAsync(tenantId, settings.ClientSecretKey, cancellationToken);
                }
            }

            return transport;
        }

        if (string.IsNullOrWhiteSpace(command.Command))
        {
            throw new ArgumentException("A stdio MCP server needs a command.");
        }

        if (!string.IsNullOrWhiteSpace(command.Url)
            || command.OAuth is not null
            || command.Authentication is { Type: not ApiToolAuthenticationType.None })
        {
            throw new ArgumentException(
                "A stdio MCP server is started from a command and takes no URL or authentication. Use the http or sse transport for a URL.");
        }

        ValidateStdioFields(command);
        await ValidateSecretEnvironmentAsync(tenantId, command, cancellationToken);
        return transport;
    }

    private static void ValidateStdioFields(SaveMcpServerCommand command)
    {
        var secretFields = new List<(string Field, string? Value)>
        {
            ("command", command.Command),
            ("arguments", command.Arguments)
        };
        secretFields.AddRange((command.EnvironmentVariables ?? new Dictionary<string, string>())
            .Select(variable => ($"environmentVariables.{variable.Key}", (string?)variable.Value)));
        PlaintextSecretDetector.EnsureNoPlaintextSecrets(secretFields);
    }

    // Fills the flat Parameters of a discovered MCP tool for the admin UI. The model is shown the server's own schema
    // (ManagedMcpTool.InputSchema), not this summary.
    private static IReadOnlyList<ToolParameterDescriptor> SummariseParameters(
        McpTool tool)
    {
        if (tool.InputSchema is not JsonObject schema
            || schema["properties"] is not JsonObject properties)
        {
            return [];
        }

        var required = schema["required"] is JsonArray requiredArray
            ? requiredArray
                .Select(value => value?.ToString() ?? string.Empty)
                .ToHashSet(StringComparer.OrdinalIgnoreCase)
            : [];
        return properties.Select(property =>
        {
            var definition = property.Value as JsonObject;
            return new ToolParameterDescriptor(
                property.Key,
                definition?["description"]?.ToString(),
                definition?["type"]?.ToString() ?? "string",
                required.Contains(property.Key));
        }).ToArray();
    }

    private static IReadOnlyList<ApiToolParameter> NormalizeParameters(
        IReadOnlyList<ApiToolParameter>? parameters)
        => (parameters ?? [])
            .Select(parameter => parameter with
            {
                Name = (parameter.Name ?? string.Empty).Trim(),
                Description = (parameter.Description ?? string.Empty).Trim(),
                Type = string.IsNullOrWhiteSpace(parameter.Type)
                    ? "string"
                    : parameter.Type.Trim().ToLowerInvariant()
            })
            .ToArray();

    private async ValueTask<string> SubstituteAsync(
        string? text,
        PlaceholderResolutionContext context,
        CancellationToken cancellationToken)
        => string.IsNullOrEmpty(text) || _placeholders is null
            ? text ?? string.Empty
            : await _placeholders.SubstituteAsync(text, context, cancellationToken);

    private static IReadOnlyDictionary<string, string> NormalizeEnvironmentVariables(
        IReadOnlyDictionary<string, string>? environmentVariables)
        => (environmentVariables ?? new Dictionary<string, string>())
            .Where(variable =>
                !string.IsNullOrWhiteSpace(variable.Key)
                && !string.IsNullOrWhiteSpace(variable.Value))
            .ToDictionary(
                variable => variable.Key.Trim(),
                variable => variable.Value.Trim());

    private static IReadOnlyDictionary<string, string> NormalizeHeaders(
        IReadOnlyDictionary<string, string>? headers)
        => (headers ?? new Dictionary<string, string>())
            .Where(header =>
                !string.IsNullOrWhiteSpace(header.Key)
                && !string.IsNullOrWhiteSpace(header.Value))
            .ToDictionary(
                header => header.Key.Trim(),
                header => header.Value.Trim(),
                StringComparer.OrdinalIgnoreCase);

    private static IReadOnlyList<string> NormalizeList(
        IReadOnlyList<string>? values)
        => (values ?? [])
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static string? NormalizeOptional(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>
    /// Builds the function name of a new managed tool: a readable base cut to fit, then a short unique suffix. The suffix is
    /// never cut, so two tools cannot collide because of a long name. MCP tools of one server share the server id, so they also
    /// carry a hash of their full tool name. Names already stored are never rebuilt.
    /// </summary>
    internal static string BuildExposedName(
        string prefix,
        string name,
        Guid id,
        bool includeNameHash = false)
    {
        var suffix = id.ToString("N")[..12];
        if (includeNameHash)
        {
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(name)));
            suffix += "_" + hash[..8].ToLowerInvariant();
        }

        return ToolFunctionName.Normalize($"{prefix}_{name}", 64 - suffix.Length - 1) + "_" + suffix;
    }

    private static string Slug(string value) => ToolFunctionName.Normalize(value);

    private static string NormalizeTenant(string tenantId)
        => string.IsNullOrWhiteSpace(tenantId)
            ? "default"
            : tenantId.Trim().ToLowerInvariant();
}

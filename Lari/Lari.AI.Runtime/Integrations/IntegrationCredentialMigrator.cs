using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Integrations.Domain;
using Lari.AI.Core.Integrations.Ports;
using Lari.AI.Runtime.Integrations.ManagedApi;
using Lari.AI.Runtime.Integrations.Mcp;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lari.AI.Runtime.Integrations;

/// <summary>
/// Moves credentials that older definitions kept as header or environment values into tenant secrets, one tool or server at
/// a time and only when that tool or server is first read (administration listing, discovery, first call).
/// <para>
/// A migration is idempotent: once the raw value is gone from the stored definition there is nothing left to move. It never
/// overwrites a secret (see <see cref="IntegrationSecrets.StoreWithoutOverwriteAsync"/>), so a restart or a second instance
/// running the same migration converges on the same secret. Failure leaves the definition unchanged and sets
/// <c>CredentialMigrationFailed</c>. Each outcome is recorded in the security audit with the names involved, never a value.
/// </para>
/// </summary>
public sealed partial class IntegrationCredentialMigrator
{
    private const string AuditIdentifier = "integration-credential-migration";

    [GeneratedRegex(@"[^A-Za-z0-9_.-]+", RegexOptions.CultureInvariant)]
    private static partial Regex NotKeyCharacters();

    [GeneratedRegex(@"^\$\{\{\s*secret:([A-Za-z0-9_.-]+)\s*\}\}$", RegexOptions.CultureInvariant)]
    private static partial Regex WholeSecretReference();

    private readonly IIntegrationCatalogStore _catalog;
    private readonly IntegrationSecrets _secrets;
    private readonly ISecurityAuditStore? _audit;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _locks = new();

    /// <summary>Creates the migrator.</summary>
    public IntegrationCredentialMigrator(
        IIntegrationCatalogStore catalog,
        IntegrationSecrets secrets,
        IEnumerable<ISecurityAuditStore>? auditStores = null,
        ILogger<IntegrationCredentialMigrator>? logger = null)
    {
        _catalog = catalog;
        _secrets = secrets;
        _audit = auditStores?.FirstOrDefault();
        _logger = logger ?? NullLogger<IntegrationCredentialMigrator>.Instance;
    }

    /// <summary>Migrates every API tool and MCP server of the tenant that still holds a raw credential.</summary>
    public async ValueTask MigrateTenantAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        foreach (var tool in await _catalog.ListApiToolsAsync(tenantId, cancellationToken))
        {
            await EnsureApiToolAsync(tool, tenantId, cancellationToken);
        }

        foreach (var server in await _catalog.ListMcpServersAsync(tenantId, cancellationToken))
        {
            await EnsureMcpServerAsync(server, tenantId, cancellationToken);
        }
    }

    /// <summary>Whether the tool still holds credentials as raw text instead of references to secrets.</summary>
    public static bool HasRawCredentials(ApiToolRecord tool)
        => tool.Headers.Any(header => ApiToolHeaderMasking.IsRawCredentialHeader(header.Key, header.Value));

    /// <summary>Whether the server still holds credentials as raw text instead of references to secrets.</summary>
    public static bool HasRawCredentials(McpServerRecord server)
        => server.EnvironmentVariables.Any(variable => IsMigratableVariable(variable.Key, variable.Value));

    /// <summary>Returns the tool as it is after migration (the same instance when there was nothing to move).</summary>
    public async ValueTask<ApiToolRecord> EnsureApiToolAsync(
        ApiToolRecord tool,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        if (!HasRawCredentials(tool))
        {
            return tool;
        }

        var gate = _locks.GetOrAdd(tool.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            // Re-read under the lock: another caller may have migrated this tool, or an administrator may have edited it.
            var current = await _catalog.GetApiToolAsync(tool.Id, tenantId, cancellationToken) ?? tool;
            if (!HasRawCredentials(current))
            {
                return current;
            }

            try
            {
                if (!_secrets.IsAvailable)
                {
                    throw new InvalidOperationException("No secret store is configured.");
                }

                var (migrated, audits) = await MigrateApiToolAsync(current, tenantId, cancellationToken);
                await _catalog.UpsertApiToolAsync(migrated, cancellationToken);
                await ReportMigratedAsync(tool.Id, tenantId, audits, cancellationToken);
                return migrated;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return await FlagFailureAsync(current, tenantId, exception, cancellationToken);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Moves the credentials of the server to secrets and returns the updated record.</summary>
    public async ValueTask<McpServerRecord> EnsureMcpServerAsync(
        McpServerRecord server,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        if (!HasRawCredentials(server))
        {
            return server;
        }

        var gate = _locks.GetOrAdd(server.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var current = await _catalog.GetMcpServerAsync(server.Id, tenantId, cancellationToken) ?? server;
            if (!HasRawCredentials(current))
            {
                return current;
            }

            try
            {
                var (migrated, audits) = await MigrateMcpServerAsync(current, tenantId, cancellationToken);
                await _catalog.UpsertMcpServerAsync(migrated, cancellationToken);
                await ReportMigratedAsync(server.Id, tenantId, audits, cancellationToken);
                return migrated;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return await FlagFailureAsync(current, tenantId, exception, cancellationToken);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async ValueTask<(ApiToolRecord Tool, List<string> Audits)> MigrateApiToolAsync(
        ApiToolRecord tool,
        string tenantId,
        CancellationToken cancellationToken)
    {
        var headers = tool.Headers.ToDictionary(header => header.Key, header => header.Value, StringComparer.OrdinalIgnoreCase);
        var authentication = tool.Authentication;
        var authenticationFree = authentication is null || authentication.Type == ApiToolAuthenticationType.None;
        var candidates = tool.Headers
            .Where(header => ApiToolHeaderMasking.IsRawCredentialHeader(header.Key, header.Value))
            .OrderBy(header => header.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(header => header.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var audits = new List<string>();

        foreach (var header in candidates)
        {
            var isCookie = header.Key.Contains("cookie", StringComparison.OrdinalIgnoreCase);
            var baseKey = $"tool-{tool.Id:N}-{Slug(header.Key)}";
            if (authenticationFree && !isCookie)
            {
                var (type, secret, username) = Infer(header.Key, header.Value);
                var (key, outcome) = await _secrets.StoreWithoutOverwriteAsync(tenantId, baseKey, secret, cancellationToken);
                authentication = new ApiToolAuthentication(
                    type,
                    key,
                    type == ApiToolAuthenticationType.ApiKey ? header.Key : null,
                    username);
                authenticationFree = false;
                headers.Remove(header.Key);
                audits.Add($"API tool '{tool.Name}': header '{header.Key}' moved to secret '{key}' ({outcome}) as {type} authentication");
            }
            else
            {
                // One authentication slot only: the remaining credential headers keep their name and carry a reference.
                var (key, outcome) = await _secrets.StoreWithoutOverwriteAsync(tenantId, baseKey, header.Value, cancellationToken);
                headers[header.Key] = "${{secret:" + key + "}}";
                audits.Add($"API tool '{tool.Name}': header '{header.Key}' moved to secret '{key}' ({outcome}) as a header reference");
            }
        }

        return (tool with
        {
            Headers = headers,
            Authentication = authentication,
            CredentialMigrationFailed = false,
            UpdatedAt = DateTimeOffset.UtcNow
        }, audits);
    }

    private async ValueTask<(McpServerRecord Server, List<string> Audits)> MigrateMcpServerAsync(
        McpServerRecord server,
        string tenantId,
        CancellationToken cancellationToken)
    {
        var plain = server.EnvironmentVariables.ToDictionary(variable => variable.Key, variable => variable.Value);
        var references = server.SecretEnvironmentVariables.ToDictionary(variable => variable.Key, variable => variable.Value);
        var audits = new List<string>();
        foreach (var variable in server.EnvironmentVariables.Where(variable => IsMigratableVariable(variable.Key, variable.Value)))
        {
            var whole = WholeSecretReference().Match(variable.Value.Trim());
            if (whole.Success)
            {
                // Already a reference: record it as one, no new secret.
                references[variable.Key] = whole.Groups[1].Value;
                plain.Remove(variable.Key);
                audits.Add($"MCP server '{server.Name}': variable '{variable.Key}' recorded as a reference to secret '{whole.Groups[1].Value}'");
                continue;
            }

            if (!_secrets.IsAvailable)
            {
                throw new InvalidOperationException("No secret store is configured.");
            }

            var (key, outcome) = await _secrets.StoreWithoutOverwriteAsync(
                tenantId, $"mcp-{server.Id:N}-{Slug(variable.Key)}", variable.Value, cancellationToken);
            references[variable.Key] = key;
            plain.Remove(variable.Key);
            audits.Add($"MCP server '{server.Name}': variable '{variable.Key}' moved to secret '{key}' ({outcome})");
        }

        return (server with
        {
            EnvironmentVariables = plain,
            SecretEnvironmentVariables = references,
            CredentialMigrationFailed = false,
            UpdatedAt = DateTimeOffset.UtcNow
        }, audits);
    }

    private static bool IsMigratableVariable(string name, string value)
        => McpEnvironmentVariableMasking.IsCredentialName(name)
            && !string.IsNullOrWhiteSpace(value)
            && (WholeSecretReference().IsMatch(value.Trim())
                || !value.Contains("${{", StringComparison.Ordinal));

    // Authorization "Bearer x" -> bearer, "Basic base64(user:password)" -> basic, anything else -> API key header.
    private static (ApiToolAuthenticationType Type, string Secret, string? Username) Infer(string headerName, string value)
    {
        var text = value.Trim();
        if (headerName.Equals("Authorization", StringComparison.OrdinalIgnoreCase))
        {
            if (text.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) && text.Length > 7)
            {
                return (ApiToolAuthenticationType.Bearer, text[7..].Trim(), null);
            }

            if (text.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase) && text.Length > 6)
            {
                try
                {
                    var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(text[6..].Trim()));
                    var separator = decoded.IndexOf(':');
                    if (separator > 0)
                    {
                        return (ApiToolAuthenticationType.Basic, decoded[(separator + 1)..], decoded[..separator]);
                    }
                }
                catch (FormatException)
                {
                    // Not Base64: keep the whole value as an opaque header credential below.
                }
            }
        }

        return (ApiToolAuthenticationType.ApiKey, text, null);
    }

    private async ValueTask<ApiToolRecord> FlagFailureAsync(
        ApiToolRecord tool, string tenantId, Exception exception, CancellationToken cancellationToken)
    {
        if (tool.CredentialMigrationFailed)
        {
            return tool;
        }

        var flagged = tool with { CredentialMigrationFailed = true };
        await TryFlagAsync(() => _catalog.UpsertApiToolAsync(flagged, CancellationToken.None).AsTask());
        await ReportFailureAsync(tool.Id, $"API tool '{tool.Name}'", tenantId, exception, cancellationToken);
        return flagged;
    }

    private async ValueTask<McpServerRecord> FlagFailureAsync(
        McpServerRecord server, string tenantId, Exception exception, CancellationToken cancellationToken)
    {
        if (server.CredentialMigrationFailed)
        {
            return server;
        }

        var flagged = server with { CredentialMigrationFailed = true };
        await TryFlagAsync(() => _catalog.UpsertMcpServerAsync(flagged, CancellationToken.None).AsTask());
        await ReportFailureAsync(server.Id, $"MCP server '{server.Name}'", tenantId, exception, cancellationToken);
        return flagged;
    }

    private static async Task TryFlagAsync(Func<Task> save)
    {
        try
        {
            await save();
        }
        catch (Exception)
        {
            // The flag is advisory; the definition itself is unchanged either way.
        }
    }

    private async ValueTask ReportFailureAsync(
        Guid id, string subject, string tenantId, Exception exception, CancellationToken cancellationToken)
    {
        // The exception type is reported, not its message: a store error could quote what it was asked to write.
        var detail = $"{subject}: moving credentials to secrets failed ({exception.GetType().Name}); the definition is unchanged";
        LogFailed(id, exception.GetType().Name);
        await RecordAsync(tenantId, SecurityAuditAction.IntegrationCredentialMigrationFailed, detail, cancellationToken);
    }

    private async ValueTask ReportMigratedAsync(
        Guid id, string tenantId, List<string> audits, CancellationToken cancellationToken)
    {
        foreach (var detail in audits)
        {
            LogMigrated(id, detail);
            await RecordAsync(tenantId, SecurityAuditAction.IntegrationCredentialMigrated, detail, cancellationToken);
        }
    }

    private async ValueTask RecordAsync(
        string tenantId, SecurityAuditAction action, string detail, CancellationToken cancellationToken)
    {
        if (_audit is null)
        {
            return;
        }

        try
        {
            await _audit.RecordAsync(
                new SecurityAuditEntry(Guid.CreateVersion7(), tenantId, null, AuditIdentifier, action, detail, DateTimeOffset.UtcNow),
                cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // An audit store failure must not undo or block a migration.
            LogAuditFailed(exception.GetType().Name);
        }
    }

    private static string Slug(string value)
        => NotKeyCharacters().Replace(value.Trim().ToLowerInvariant(), "-").Trim('-');

    private void LogMigrated(Guid id, string detail)
        => _logger.LogInformation("Integration {IntegrationId}: {Detail}", id, detail);

    private void LogFailed(Guid id, string errorType)
        => _logger.LogWarning("Integration {IntegrationId}: credential migration failed ({ErrorType})", id, errorType);

    private void LogAuditFailed(string errorType)
        => _logger.LogWarning("Credential migration audit entry could not be recorded ({ErrorType})", errorType);
}

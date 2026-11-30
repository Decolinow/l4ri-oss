using System.Diagnostics.Metrics;
using System.Text.Json.Nodes;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Ports;

namespace Lari.AI.Runtime.Integrations.Mcp.OAuth;

/// <summary>
/// Writes the audit entries of the OAuth sign-in (start, success, failure, re-authorization needed, disconnect, registration) and
/// counts refreshes. The detail names the server, the issuer host and the scope list; never a token, code, state, URL query or
/// client secret. A routine successful refresh is the metric <c>lari.mcp.oauth.refresh</c>, not an entry.
/// </summary>
public sealed class McpOAuthAuditor(ISecurityAuditStore? store = null, TimeProvider? clock = null)
{
    /// <summary>The meter name, shared with the other runtime metrics.</summary>
    public const string MeterName = LariDiagnostics.ServiceName;

    // On the shared runtime meter (a second Meter instance with the same name would be a second source for every listener).
    private static readonly Counter<long> RefreshCounter = LariDiagnostics.Meter.CreateCounter<long>(
        "lari.mcp.oauth.refresh",
        unit: "{refresh}",
        description: "Token refreshes of OAuth-connected MCP servers, by outcome (success or failure) and reason; no server name label");

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>Counts a token refresh by outcome and reason.</summary>
    public static void CountRefresh(string outcome, string reason)
        => RefreshCounter.Add(1, new KeyValuePair<string, object?>("outcome", outcome), new KeyValuePair<string, object?>("reason", reason));

    /// <summary>
    /// Records a security audit entry about an MCP OAuth action, when an audit store is available.
    /// </summary>
    public async ValueTask RecordAsync(
        SecurityAuditAction action,
        string tenantId,
        string? userId,
        Guid serverId,
        string serverName,
        string? issuerHost,
        IEnumerable<string>? scopes,
        string? note = null)
    {
        if (store is null)
        {
            return;
        }

        var detail = new JsonObject { ["server"] = serverName };
        if (!string.IsNullOrEmpty(issuerHost))
        {
            detail["issuerHost"] = issuerHost;
        }

        if (scopes is not null)
        {
            detail["scopes"] = string.Join(' ', scopes);
        }

        if (!string.IsNullOrEmpty(note))
        {
            detail["note"] = note;
        }

        try
        {
            await store.RecordAsync(
                new SecurityAuditEntry(Guid.NewGuid(), tenantId, userId, serverId.ToString(), action, detail.ToJsonString(), _clock.GetUtcNow()),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // An audit store that is down must not break a token refresh or a disconnect.
        }
    }
}

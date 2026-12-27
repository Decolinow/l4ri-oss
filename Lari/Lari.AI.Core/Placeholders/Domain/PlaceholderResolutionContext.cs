using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Secrets.Ports;
using System.Collections.Concurrent;

namespace Lari.AI.Core.Placeholders.Domain;

/// <summary>
/// What a placeholder resolver may know about the run it resolves for. Holds a per-instance cache of resolved values.
/// </summary>
public sealed class PlaceholderResolutionContext
{
    /// <summary>The permission ceiling of the run, applied to tools called to resolve placeholders; null when none.</summary>
    public IReadOnlyList<string>? PermissionCeiling { get; init; }
    /// <summary>The run the text belongs to.</summary>
    public required AgentRunId RunId { get; init; }
    /// <summary>The agent that runs.</summary>
    public required AgentId AgentId { get; init; }
    /// <summary>Name of the agent. Empty when unknown.</summary>
    public string AgentName { get; init; } = string.Empty;
    /// <summary>The tenant of the run. Empty when unknown.</summary>
    public string TenantId { get; init; } = string.Empty;
    /// <summary>The user of the run. Empty when unknown.</summary>
    public string UserId { get; init; } = string.Empty;
    /// <summary>The chat session of the run. Empty when none.</summary>
    public string SessionId { get; init; } = string.Empty;
    /// <summary>The scope the host pinned the run to (<c>AgentRunRequest.BrandId</c>); <c>null</c> when none.</summary>
    public string? KnowledgeScope { get; init; }
    /// <summary>Whether the current tool call was approved by a person.</summary>
    public bool ApprovalGranted { get; init; }

    /// <summary>Gives access to tenant secrets; <c>null</c> when none are available.</summary>
    public ISecretStore? SecretStore { get; init; }

    /// <summary>
    /// Who authored the text being substituted. Defaults to <see cref="PlaceholderTrust.Untrusted"/> so that a
    /// caller which does not state its trust can never expand secrets or configured values.
    /// </summary>
    public PlaceholderTrust Trust { get; init; } = PlaceholderTrust.Untrusted;

    private readonly ConcurrentDictionary<string, string?> _cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Values already resolved in this context, by placeholder name (case-insensitive).</summary>
    public IDictionary<string, string?> Cache => _cache;

    /// <summary>
    /// Returns a context with the same run identity and the given trust. The returned context has its own
    /// resolution cache, so a value resolved under one trust level is never reused under another.
    /// </summary>
    public PlaceholderResolutionContext WithTrust(PlaceholderTrust trust) => new()
    {
        RunId = RunId,
        AgentId = AgentId,
        AgentName = AgentName,
        TenantId = TenantId,
        UserId = UserId,
        SessionId = SessionId,
        KnowledgeScope = KnowledgeScope,
        ApprovalGranted = ApprovalGranted,
        SecretStore = SecretStore,
        Trust = trust
    };
}

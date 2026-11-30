using Lari.AI.Core.Skills.Domain;

namespace Lari.AI.Core.Skills.Ports;

/// <summary>
/// Tenant-aware catalog for reusable skills. Empty <c>TenantId</c> means a
/// shared default; a tenant definition with the same key overrides it — the
/// same override semantics as <c>Lari.AI.Core.Prompts.Ports.IPromptCatalog</c>.
/// </summary>
public interface ISkillCatalog
{
    /// <summary>The skills visible to the tenant, ordered by key: the shared ones, each replaced by the tenant override with the same key. <paramref name="ownerModule"/> limits it to one owner; null lists all. Disabled skills are included.</summary>
    ValueTask<IReadOnlyList<SkillDefinition>> ListAsync(
        string tenantId,
        string? ownerModule = null,
        CancellationToken cancellationToken = default);

    /// <summary>The tenant definition of <paramref name="key"/> when there is one, otherwise the shared one; <see langword="null"/> when neither exists.</summary>
    ValueTask<SkillDefinition?> GetAsync(
        string key,
        string tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>Validates (<see cref="SkillValidation.EnsureValid"/>) and stores the skill under its tenant and key, replacing an existing one.</summary>
    ValueTask UpsertAsync(
        SkillDefinition skill,
        CancellationToken cancellationToken = default);

    /// <summary>Removes the definition stored for exactly this tenant and key (the shared one is untouched when <paramref name="tenantId"/> is set). <see langword="false"/> when there was none.</summary>
    ValueTask<bool> RemoveAsync(
        string key,
        string tenantId,
        CancellationToken cancellationToken = default);
}

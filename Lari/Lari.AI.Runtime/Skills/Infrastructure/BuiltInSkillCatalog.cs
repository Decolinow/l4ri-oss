using Lari.AI.Core.Skills.Domain;
using Lari.AI.Core.Skills.Ports;

namespace Lari.AI.Runtime.Skills.Infrastructure;

/// <summary>
/// Overlays shared built-in skills on a persistent catalog. Tenant or shared
/// persisted records win by key, so administrators can override a built-in
/// without losing the default for tenants that did not customize it.
/// </summary>
public sealed class BuiltInSkillCatalog(
    ISkillCatalog backing,
    IEnumerable<SkillDefinition> builtIns) : ISkillCatalog
{
    private readonly IReadOnlyList<SkillDefinition> _builtIns = builtIns.ToArray();

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<SkillDefinition>> ListAsync(
        string tenantId,
        string? ownerModule = null,
        CancellationToken cancellationToken = default)
    {
        var merged = _builtIns
            .Where(skill => ownerModule is null
                || skill.OwnerModule.Equals(ownerModule, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(skill => skill.Key, StringComparer.OrdinalIgnoreCase);

        foreach (var skill in await backing.ListAsync(tenantId, ownerModule, cancellationToken).ConfigureAwait(false))
        {
            merged[skill.Key] = skill;
        }

        return merged.Values
            .OrderBy(skill => skill.Key, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <inheritdoc />
    public async ValueTask<SkillDefinition?> GetAsync(
        string key,
        string tenantId,
        CancellationToken cancellationToken = default)
        => await backing.GetAsync(key, tenantId, cancellationToken).ConfigureAwait(false)
            ?? _builtIns.FirstOrDefault(skill => skill.IsEnabled
                && skill.Key.Equals(key.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <inheritdoc />
    public ValueTask UpsertAsync(
        SkillDefinition skill,
        CancellationToken cancellationToken = default)
        => backing.UpsertAsync(skill, cancellationToken);

    /// <inheritdoc />
    public ValueTask<bool> RemoveAsync(
        string key,
        string tenantId,
        CancellationToken cancellationToken = default)
        => backing.RemoveAsync(key, tenantId, cancellationToken);
}

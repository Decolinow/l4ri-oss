using System.Collections.Concurrent;
using Lari.AI.Core.Skills.Domain;
using Lari.AI.Core.Skills.Ports;

namespace Lari.AI.Runtime.Skills.Infrastructure.InMemory;

/// <summary>A skill catalog that keeps skills in memory, for a single process.</summary>
public sealed class InMemorySkillCatalog : ISkillCatalog
{
    private readonly ConcurrentDictionary<(string TenantId, string Key), SkillDefinition> _skills = new();

    /// <summary>Creates the catalog, optionally with skills.</summary>
    public InMemorySkillCatalog(IEnumerable<SkillDefinition>? seed = null)
    {
        foreach (var skill in seed ?? [])
        {
            SkillValidation.EnsureValid(skill);
            _skills[Key(skill.TenantId, skill.Key)] = skill;
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<SkillDefinition>> ListAsync(
        string tenantId,
        string? ownerModule = null,
        CancellationToken cancellationToken = default)
    {
        var merged = new Dictionary<string, SkillDefinition>(StringComparer.OrdinalIgnoreCase);

        foreach (var skill in _skills.Values.Where(skill => skill.TenantId.Length == 0))
        {
            if (ownerModule is null || skill.OwnerModule.Equals(ownerModule, StringComparison.OrdinalIgnoreCase))
            {
                merged[skill.Key] = skill;
            }
        }

        if (!string.IsNullOrEmpty(tenantId))
        {
            foreach (var skill in _skills.Values.Where(skill => skill.TenantId == tenantId))
            {
                if (ownerModule is null || skill.OwnerModule.Equals(ownerModule, StringComparison.OrdinalIgnoreCase))
                {
                    merged[skill.Key] = skill;
                }
            }
        }

        return new ValueTask<IReadOnlyList<SkillDefinition>>(
            merged.Values.OrderBy(skill => skill.Key, StringComparer.OrdinalIgnoreCase).ToArray());
    }

    /// <inheritdoc />
    public ValueTask<SkillDefinition?> GetAsync(
        string key,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrEmpty(tenantId)
            && _skills.TryGetValue(Key(tenantId, key), out var tenantSkill))
        {
            return new ValueTask<SkillDefinition?>(tenantSkill);
        }

        _skills.TryGetValue(Key(string.Empty, key), out var sharedSkill);
        return new ValueTask<SkillDefinition?>(sharedSkill);
    }

    /// <inheritdoc />
    public ValueTask UpsertAsync(SkillDefinition skill, CancellationToken cancellationToken = default)
    {
        SkillValidation.EnsureValid(skill);
        _skills[Key(skill.TenantId, skill.Key)] = skill;
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<bool> RemoveAsync(
        string key,
        string tenantId,
        CancellationToken cancellationToken = default)
        => new(_skills.TryRemove(Key(tenantId, key), out _));

    private static (string TenantId, string Key) Key(string tenantId, string key)
        => (tenantId, key.ToLowerInvariant());
}

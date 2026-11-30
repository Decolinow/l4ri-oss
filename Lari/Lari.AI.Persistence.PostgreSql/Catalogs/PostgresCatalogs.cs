using Lari.AI.Core.Placeholders.Domain;
using Lari.AI.Core.Placeholders.Ports;
using Lari.AI.Core.Prompts.Domain;
using Lari.AI.Core.Prompts.Ports;
using Lari.AI.Core.Skills.Domain;
using Lari.AI.Core.Skills.Ports;
using Npgsql;

namespace Lari.AI.Persistence.PostgreSql.Catalogs;

/// <summary>Durable <see cref="IPromptCatalog"/>; keys are lower-cased on lookup and removal.</summary>
public sealed class PostgresPromptCatalog(NpgsqlDataSource dataSource)
    : PostgresTenantCatalogBase<PromptDefinition>(dataSource, "lari_prompts", p => p.TenantId, p => p.Key, p => p.OwnerModule, k => k.Trim().ToLowerInvariant()),
      IPromptCatalog
{
    /// <inheritdoc />
    /// <remarks>Returns the shared entries (empty tenant id) with the tenant's own entries merged over them by key; <paramref name="ownerModule"/> narrows both sets when given. Ordered by key, ignoring case.</remarks>
    public ValueTask<IReadOnlyList<PromptDefinition>> ListAsync(string tenantId, string? ownerModule = null, CancellationToken cancellationToken = default)
        => ListCoreAsync(tenantId, ownerModule, cancellationToken);

    /// <inheritdoc />
    /// <remarks>The key is trimmed and lower-cased; the tenant's entry wins over the shared one.</remarks>
    public ValueTask<PromptDefinition?> GetAsync(string key, string tenantId, CancellationToken cancellationToken = default)
        => GetCoreAsync(key, tenantId, cancellationToken);

    /// <inheritdoc />
    /// <remarks>The prompt is validated with <see cref="PromptValidation.EnsureValid"/> before it is stored under its tenant and key.</remarks>
    public ValueTask UpsertAsync(PromptDefinition prompt, CancellationToken cancellationToken = default)
    {
        PromptValidation.EnsureValid(prompt);
        return UpsertCoreAsync(prompt, cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Removes the entry of exactly this tenant (the shared one is not touched); the key is trimmed and lower-cased.</remarks>
    public ValueTask<bool> RemoveAsync(string key, string tenantId, CancellationToken cancellationToken = default)
        => RemoveCoreAsync(key, tenantId, cancellationToken);
}

/// <summary>Durable <see cref="ISkillCatalog"/>; keys are lower-cased on lookup and removal.</summary>
public sealed class PostgresSkillCatalog(NpgsqlDataSource dataSource)
    : PostgresTenantCatalogBase<SkillDefinition>(dataSource, "lari_skills", s => s.TenantId, s => s.Key, s => s.OwnerModule, k => k.Trim().ToLowerInvariant()),
      ISkillCatalog
{
    /// <inheritdoc />
    /// <remarks>Returns the shared entries (empty tenant id) with the tenant's own entries merged over them by key; <paramref name="ownerModule"/> narrows both sets when given. Ordered by key, ignoring case.</remarks>
    public ValueTask<IReadOnlyList<SkillDefinition>> ListAsync(string tenantId, string? ownerModule = null, CancellationToken cancellationToken = default)
        => ListCoreAsync(tenantId, ownerModule, cancellationToken);

    /// <inheritdoc />
    /// <remarks>The key is trimmed and lower-cased; the tenant's entry wins over the shared one.</remarks>
    public ValueTask<SkillDefinition?> GetAsync(string key, string tenantId, CancellationToken cancellationToken = default)
        => GetCoreAsync(key, tenantId, cancellationToken);

    /// <inheritdoc />
    /// <remarks>The skill is validated with <see cref="SkillValidation.EnsureValid"/> before it is stored under its tenant and key.</remarks>
    public ValueTask UpsertAsync(SkillDefinition skill, CancellationToken cancellationToken = default)
    {
        SkillValidation.EnsureValid(skill);
        return UpsertCoreAsync(skill, cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Removes the entry of exactly this tenant (the shared one is not touched); the key is trimmed and lower-cased.</remarks>
    public ValueTask<bool> RemoveAsync(string key, string tenantId, CancellationToken cancellationToken = default)
        => RemoveCoreAsync(key, tenantId, cancellationToken);
}

/// <summary>Durable <see cref="IPlaceholderRegistry"/>; names are matched exactly.</summary>
public sealed class PostgresPlaceholderRegistry(NpgsqlDataSource dataSource)
    : PostgresTenantCatalogBase<PlaceholderDefinition>(dataSource, "lari_placeholders", p => p.TenantId, p => p.Name, _ => null, k => k),
      IPlaceholderRegistry
{
    /// <inheritdoc />
    /// <remarks>Returns the shared definitions (empty tenant id) with the tenant's own merged over them by name; ordered by name, ignoring case.</remarks>
    public async ValueTask<IReadOnlyList<PlaceholderDefinition>> ListAsync(string tenantId, CancellationToken cancellationToken = default)
        => await ListCoreAsync(tenantId, null, cancellationToken);

    /// <inheritdoc />
    /// <remarks>The name is matched exactly; the tenant's definition wins over the shared one.</remarks>
    public ValueTask<PlaceholderDefinition?> GetAsync(string name, string tenantId, CancellationToken cancellationToken = default)
        => GetCoreAsync(name, tenantId, cancellationToken);

    /// <inheritdoc />
    /// <remarks>The definition is validated with <see cref="PlaceholderValidation.EnsureValid"/> before it is stored under its tenant and name.</remarks>
    public ValueTask UpsertAsync(PlaceholderDefinition definition, CancellationToken cancellationToken = default)
    {
        PlaceholderValidation.EnsureValid(definition);
        return UpsertCoreAsync(definition, cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Removes the definition of exactly this tenant (the shared one is not touched).</remarks>
    public ValueTask<bool> RemoveAsync(string name, string tenantId, CancellationToken cancellationToken = default)
        => RemoveCoreAsync(name, tenantId, cancellationToken);
}

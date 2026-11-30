using System.Collections.Concurrent;
using Lari.AI.Core.Prompts.Domain;
using Lari.AI.Core.Prompts.Ports;

namespace Lari.AI.Runtime.Prompts.Infrastructure.InMemory;

/// <summary>A prompt catalog that keeps prompts in memory, for a single process.</summary>
public sealed class InMemoryPromptCatalog : IPromptCatalog
{
    private readonly ConcurrentDictionary<(string TenantId, string Key), PromptDefinition> _prompts = new();

    /// <summary>Creates the catalog, optionally with prompts.</summary>
    public InMemoryPromptCatalog(IEnumerable<PromptDefinition>? seed = null)
    {
        foreach (var prompt in seed ?? [])
        {
            PromptValidation.EnsureValid(prompt);
            _prompts[Key(prompt.TenantId, prompt.Key)] = prompt;
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<PromptDefinition>> ListAsync(
        string tenantId,
        string? ownerModule = null,
        CancellationToken cancellationToken = default)
    {
        var merged = new Dictionary<string, PromptDefinition>(StringComparer.OrdinalIgnoreCase);

        foreach (var prompt in _prompts.Values.Where(prompt => prompt.TenantId.Length == 0))
        {
            if (ownerModule is null || prompt.OwnerModule.Equals(ownerModule, StringComparison.OrdinalIgnoreCase))
            {
                merged[prompt.Key] = prompt;
            }
        }

        if (!string.IsNullOrEmpty(tenantId))
        {
            foreach (var prompt in _prompts.Values.Where(prompt => prompt.TenantId == tenantId))
            {
                if (ownerModule is null || prompt.OwnerModule.Equals(ownerModule, StringComparison.OrdinalIgnoreCase))
                {
                    merged[prompt.Key] = prompt;
                }
            }
        }

        return new ValueTask<IReadOnlyList<PromptDefinition>>(
            merged.Values.OrderBy(prompt => prompt.Key, StringComparer.OrdinalIgnoreCase).ToArray());
    }

    /// <inheritdoc />
    public ValueTask<PromptDefinition?> GetAsync(
        string key,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrEmpty(tenantId)
            && _prompts.TryGetValue(Key(tenantId, key), out var tenantPrompt))
        {
            return new ValueTask<PromptDefinition?>(tenantPrompt);
        }

        _prompts.TryGetValue(Key(string.Empty, key), out var sharedPrompt);
        return new ValueTask<PromptDefinition?>(sharedPrompt);
    }

    /// <inheritdoc />
    public ValueTask UpsertAsync(PromptDefinition prompt, CancellationToken cancellationToken = default)
    {
        PromptValidation.EnsureValid(prompt);
        _prompts[Key(prompt.TenantId, prompt.Key)] = prompt;
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<bool> RemoveAsync(
        string key,
        string tenantId,
        CancellationToken cancellationToken = default)
        => new(_prompts.TryRemove(Key(tenantId, key), out _));

    private static (string TenantId, string Key) Key(string tenantId, string key)
        => (tenantId, key.ToLowerInvariant());
}

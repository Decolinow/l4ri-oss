using System.Collections.Concurrent;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Memory.Domain;

namespace Lari.AI.Runtime.Memory.Application;

/// <summary>How long a resolved memory configuration is reused.</summary>
public sealed record MemoryConfigCacheOptions
{
    /// <summary>The default lifetime.</summary>
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromSeconds(5);

    /// <summary>The lifetime of a cached configuration; zero or less turns the cache off.</summary>
    public TimeSpan Lifetime { get; init; } = DefaultLifetime;
}

/// <summary>
/// Reuses a resolved memory configuration for a short time, so that one turn (automatic recall, the memory tools and the search
/// behind them) resolves it once. A policy that changes is in force after at most that time. A failed resolution is not kept.
/// </summary>
public sealed class CachingMemoryConfigResolver(
    IMemoryConfigResolver inner,
    TimeSpan lifetime,
    TimeProvider? clock = null) : IMemoryConfigResolver
{
    private const int MaximumEntries = 2_000;

    private readonly ConcurrentDictionary<(string Tenant, AgentId? Agent), (MemoryConfig Config, DateTimeOffset Until)> _entries = new();
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <inheritdoc />
    public async ValueTask<MemoryConfig> ResolveAsync(
        string tenantId,
        AgentId? agentId = null,
        CancellationToken cancellationToken = default)
    {
        if (lifetime <= TimeSpan.Zero)
        {
            return await inner.ResolveAsync(tenantId, agentId, cancellationToken);
        }

        var key = (tenantId, agentId);
        var now = _clock.GetUtcNow();
        if (_entries.TryGetValue(key, out var cached) && cached.Until > now)
        {
            return cached.Config;
        }

        var config = await inner.ResolveAsync(tenantId, agentId, cancellationToken);
        if (_entries.Count >= MaximumEntries)
        {
            _entries.Clear();
        }

        _entries[key] = (config, now + lifetime);
        return config;
    }
}

using System.Collections.Concurrent;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Memory.Vector;

namespace Lari.AI.Runtime.Memory.Vector;

/// <summary>
/// What a tenant's vector tier uses right now. <see cref="Profile"/> is the embedding to search and write with; <see cref="Recorded"/> says
/// whether it is the recorded active profile (true) or the policy/host default that no vector write has recorded yet (false).
/// </summary>
/// <param name="Profile">The embedding to use.</param>
/// <param name="Recorded">Whether <paramref name="Profile"/> is the recorded active profile.</param>
/// <param name="RunTarget">The target profile of a re-embedding run that is Running, or null: saves also queue a job for its generation.</param>
/// <param name="OtherGenerations">The other generations that may still hold a point of a memory: the target of a re-embedding that is not finished (also a failed one) and the generations waiting to be dropped (<see cref="MemoryEmbeddingState.PendingPurges"/>). Erasing a memory removes its point from them too. Never the active generation.</param>
public sealed record MemoryEmbeddingResolution(
    MemoryEmbeddingProfile Profile,
    bool Recorded,
    MemoryEmbeddingProfile? RunTarget,
    IReadOnlyList<int>? OtherGenerations = null);

/// <summary>Decides which embedding profile (module, model, dimensions, generation) the vector tier of a tenant uses.</summary>
public interface IMemoryEmbeddingProfileResolver
{
    /// <summary>
    /// The profile to use. When a profile is recorded it wins over the policy (a policy value may wait for a re-embedding); when none is
    /// recorded the policy (else the host default) is used, and with <paramref name="forWrite"/> it is recorded atomically as generation 0
    /// first. A search never records. The answer may be up to the cache lifetime old.
    /// </summary>
    ValueTask<MemoryEmbeddingResolution> ResolveAsync(string tenantId, bool forWrite, CancellationToken cancellationToken = default);

    /// <summary>The same answer read from the store, ignoring and refreshing the cache (deletes use it, so no generation is missed).</summary>
    ValueTask<MemoryEmbeddingResolution> ResolveFreshAsync(string tenantId, CancellationToken cancellationToken = default);

    /// <summary>The profile a policy asks for: its module, model and dimensions, with the host default for every field it leaves unset. Generation 0 (the generation is chosen when a re-embedding starts).</summary>
    MemoryEmbeddingProfile ProfileOf(MemoryEmbeddingPolicy? policy);

    /// <summary>What the host default is: <c>Rag:DefaultEmbeddingModule</c>, <c>Memory:EmbeddingDimensions</c>, generation 0.</summary>
    MemoryEmbeddingProfile HostDefault { get; }

    /// <summary>Forgets the cached answer of a tenant (the re-embedding and the policy change call it).</summary>
    void Invalidate(string tenantId);
}

/// <summary>
/// <see cref="IMemoryEmbeddingProfileResolver"/> over the tenant memory policy and the durable embedding state. Answers are cached per
/// tenant for a short time (30 seconds by default) and dropped by <see cref="Invalidate"/>.
/// </summary>
public sealed class MemoryEmbeddingProfileResolver : IMemoryEmbeddingProfileResolver
{
    /// <summary>Default time, 30 seconds, an answer is cached per tenant.</summary>
    public static readonly TimeSpan DefaultCacheLifetime = TimeSpan.FromSeconds(30);

    private readonly IMemoryEmbeddingStateStore _states;
    private readonly IMemoryPolicyStore? _policies;
    private readonly int _hostDimensions;
    private readonly string? _hostModule;
    private readonly TimeSpan _cacheLifetime;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<string, (MemoryEmbeddingResolution Value, DateTimeOffset ExpiresAt)> _cache = new(StringComparer.Ordinal);

    /// <param name="states">The durable embedding state.</param>
    /// <param name="policies">The tenant memory policy store; null means only the host default applies.</param>
    /// <param name="hostDimensions">The host <c>Memory:EmbeddingDimensions</c>, used when the policy sets none.</param>
    /// <param name="hostModule">The host default embedding module (<c>Rag:DefaultEmbeddingModule</c>); null follows the factory default.</param>
    /// <param name="cacheLifetime">How long an answer is reused (30 seconds by default).</param>
    /// <param name="clock">Time source, for tests.</param>
    public MemoryEmbeddingProfileResolver(
        IMemoryEmbeddingStateStore states,
        IMemoryPolicyStore? policies,
        int hostDimensions,
        string? hostModule = null,
        TimeSpan? cacheLifetime = null,
        TimeProvider? clock = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(hostDimensions);
        _states = states;
        _policies = policies;
        _hostDimensions = hostDimensions;
        _hostModule = string.IsNullOrWhiteSpace(hostModule) ? null : hostModule.Trim();
        _cacheLifetime = cacheLifetime ?? DefaultCacheLifetime;
        _clock = clock ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public async ValueTask<MemoryEmbeddingResolution> ResolveAsync(string tenantId, bool forWrite, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        var key = Key(tenantId);
        if (_cache.TryGetValue(key, out var cached) && cached.ExpiresAt > _clock.GetUtcNow() && (cached.Value.Recorded || !forWrite))
        {
            return cached.Value;
        }

        return await LoadAsync(tenantId, forWrite, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<MemoryEmbeddingResolution> ResolveFreshAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        return LoadAsync(tenantId, forWrite: false, cancellationToken);
    }

    /// <inheritdoc />
    public void Invalidate(string tenantId)
    {
        if (!string.IsNullOrWhiteSpace(tenantId))
        {
            _cache.TryRemove(Key(tenantId), out _);
        }
    }

    private async ValueTask<MemoryEmbeddingResolution> LoadAsync(string tenantId, bool forWrite, CancellationToken cancellationToken)
    {
        var key = Key(tenantId);
        // Another instance may record the profile between the read and the write; the loser reads again (a few rounds are plenty).
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var state = await _states.GetAsync(tenantId, cancellationToken);
            if (state?.Active is { } active)
            {
                return Store(key, new MemoryEmbeddingResolution(active, true, RunTargetOf(state), OtherGenerationsOf(state, active)));
            }

            var effective = await EffectiveAsync(tenantId, cancellationToken);
            if (!forWrite)
            {
                return Store(key, new MemoryEmbeddingResolution(effective, false, RunTargetOf(state)));
            }

            var recorded = new MemoryEmbeddingState(tenantId, effective, state?.Run, _clock.GetUtcNow()) { PendingPurges = state?.PendingPurges };
            if (await _states.TryReplaceAsync(recorded, state?.UpdatedAt, cancellationToken))
            {
                return Store(key, new MemoryEmbeddingResolution(effective, true, RunTargetOf(recorded)));
            }
        }

        throw new InvalidOperationException("The embedding profile of the tenant could not be recorded: the state kept changing.");
    }

    private MemoryEmbeddingResolution Store(string key, MemoryEmbeddingResolution value)
    {
        _cache[key] = (value, _clock.GetUtcNow() + _cacheLifetime);
        return value;
    }

    private static IReadOnlyList<int>? OtherGenerationsOf(MemoryEmbeddingState state, MemoryEmbeddingProfile active)
    {
        var generations = new SortedSet<int>();
        if (state.Run is { Mode: MemoryReindexMode.Reindex, State: not (MemoryReindexState.Completed or MemoryReindexState.Cancelled) } run)
        {
            generations.Add(run.Target.Generation);
        }

        foreach (var purge in state.PendingPurges ?? [])
        {
            generations.Add(purge.Generation);
        }

        generations.Remove(active.Generation);
        return generations.Count == 0 ? null : generations.ToArray();
    }

    private static MemoryEmbeddingProfile? RunTargetOf(MemoryEmbeddingState? state)
        => state?.Run is { State: MemoryReindexState.Running, Mode: MemoryReindexMode.Reindex } run ? run.Target : null;

    /// <summary>The profile the policy (else the host) asks for; generation 0.</summary>
    private async ValueTask<MemoryEmbeddingProfile> EffectiveAsync(string tenantId, CancellationToken cancellationToken)
    {
        MemoryEmbeddingPolicy? policy = null;
        if (_policies is not null)
        {
            policy = (await _policies.GetAsync(tenantId, cancellationToken)).Embedding;
        }

        return ProfileOf(policy);
    }

    /// <inheritdoc />
    public MemoryEmbeddingProfile ProfileOf(MemoryEmbeddingPolicy? policy)
        => new(
            string.IsNullOrWhiteSpace(policy?.Module) ? _hostModule : policy!.Module!.Trim(),
            string.IsNullOrWhiteSpace(policy?.Model) ? null : policy!.Model!.Trim(),
            policy?.Dimensions ?? _hostDimensions,
            Generation: 0);

    /// <inheritdoc />
    public MemoryEmbeddingProfile HostDefault => new(_hostModule, null, _hostDimensions, 0);

    private static string Key(string tenantId) => tenantId.Trim().ToLowerInvariant();
}

/// <summary>The writes and deletes of the vector tier that the vector job worker (and the re-embedding) need.</summary>
public interface IMemoryVectorWriter
{
    /// <summary>
    /// Embeds <paramref name="memory"/> with <paramref name="profile"/> and writes it into the collection of the profile's generation.
    /// Throws <see cref="MemoryVectorWriteDeferredException"/> when the write should be retried later.
    /// </summary>
    Task SaveToGenerationAsync(UserMemory memory, MemoryEmbeddingProfile profile, CancellationToken cancellationToken = default);

    /// <summary>Removes the memory's point from every generation of the tenant. True when a point was removed.</summary>
    Task<bool> DeleteAsync(string tenantId, string userId, string memoryId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Drops the whole collection of one generation of one user (the old generation after a re-embedding, or the target of a cancelled one).
    /// A collection that does not exist is not an error.
    /// </summary>
    Task DeleteGenerationAsync(string tenantId, string userId, int generation, CancellationToken cancellationToken = default);

    /// <summary>
    /// Drops what the tenant's users share in a generation that is no longer used. Call it after <see cref="DeleteGenerationAsync"/>
    /// ran for each user. The default does nothing.
    /// </summary>
    Task DeleteTenantGenerationAsync(string tenantId, int generation, CancellationToken cancellationToken = default) => Task.CompletedTask;
}

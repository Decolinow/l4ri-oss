using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Memory.Vector;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Memory.Vector;
using System.Runtime.CompilerServices;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Lari.AI.Runtime.Memory.Application;

/// <summary>
/// Semantic-search memory tier backed by an <see cref="IVectorStore"/>.
/// Active only when a <see cref="ModuleCategory.VectorStorage"/> module is
/// enabled for the tenant (<see cref="RequiredCategory"/>), orchestrated by
/// <see cref="CompositeMemoryService"/> alongside the always-on full-text
/// tier. Contains no policy/audit/validation logic — that belongs to the
/// composite orchestrator, applied once regardless of how many backends are
/// active. The users of a tenant share one collection per generation, and every read and delete is restricted to the owner.
/// </summary>
public sealed class VectorMemoryBackend : IMemoryBackend, IMemoryVectorWriter
{
    private readonly IVectorStore _vectorStore;
    private readonly IRagService _ragService;
    private readonly int _embeddingDimensions;
    private readonly IVectorStoreResolver? _vectorStoreResolver;
    private readonly IRagServiceFactory? _ragServiceFactory;
    private readonly IModelCallUsageRecorder? _budgetGate;
    private readonly IMemoryEmbeddingProfileResolver? _profiles;
    // One create-once task per store and collection name: a tenant moved to another store (another module or another host) has the
    // same collection name there, where it does not exist yet. A store that is no longer used takes its entries with it. Collection
    // names are hashes of the tenant and carry the generation, so this stays small.
    private readonly ConditionalWeakTable<IVectorStore, ConcurrentDictionary<string, Lazy<Task>>> _ensuredByStore = [];

    private ConcurrentDictionary<string, Lazy<Task>> EnsuredIn(IVectorStore vectorStore)
        => _ensuredByStore.GetValue(vectorStore, static _ => new ConcurrentDictionary<string, Lazy<Task>>(StringComparer.Ordinal));

    /// <inheritdoc />
    public string BackendName => "vector";
    /// <inheritdoc />
    public ModuleCategory? RequiredCategory => ModuleCategory.VectorStorage;

    /// <summary>
    /// Creates the backend over the vector store and the retrieval service; vectors have <paramref name="embeddingDimensions"/> dimensions.
    /// </summary>
    public VectorMemoryBackend(
        IVectorStore vectorStore,
        IRagService ragService,
        int embeddingDimensions,
        IVectorStoreResolver? vectorStoreResolver = null,
        IRagServiceFactory? ragServiceFactory = null,
        IModelCallUsageRecorder? budgetGate = null,
        IMemoryEmbeddingProfileResolver? profileResolver = null)
    {
        _budgetGate = budgetGate;
        _profiles = profileResolver;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(embeddingDimensions);
        _vectorStore = vectorStore;
        _ragService = ragService;
        _embeddingDimensions = embeddingDimensions;
        _vectorStoreResolver = vectorStoreResolver;
        _ragServiceFactory = ragServiceFactory;
    }

    /// <summary>The profile used when no resolver is wired: the host dimensions, the host default module, generation 0.</summary>
    private MemoryEmbeddingProfile HostProfile => new(null, null, _embeddingDimensions, 0);

    /// <summary>
    /// Resolves the vector store and RAG service backing memory for
    /// <paramref name="tenantId"/>. See the matching helper in
    /// <c>DefaultRagManagementService</c> for the rationale — falls back to
    /// the fields injected at startup when no resolver/factory pair is
    /// supplied.
    /// </summary>
    private async Task<(IVectorStore VectorStore, IRagService Rag)> ResolveStoreAsync(
        string tenantId, MemoryEmbeddingProfile profile, CancellationToken cancellationToken)
    {
        if (_vectorStoreResolver is null || _ragServiceFactory is null)
        {
            return (_vectorStore, _ragService);
        }

        var vectorStore = await _vectorStoreResolver.ResolveAsync(tenantId, "memory", cancellationToken);

        // always build the RAG service via the
        // tenant-aware factory. The sync <c>Create</c> path dropped
        // <c>tenantId</c> and the usage tracker, so memory save/search
        // embeddings were never recorded.
        //
        // The RAG service writes and queries through a wrapper that checks the vector length against the length of the profile in
        // force, so a model that returns another length fails with EmbeddingDimensionMismatchException (both lengths named) whatever
        // the store is. The collection is still created on the resolved store itself. The profile's module and model are passed to
        // the factory, so a tenant's chosen embedding is used for the write and for the query alike.
        var rag = await _ragServiceFactory.CreateAsync(
            new DimensionCheckedVectorStore(vectorStore, profile.Dimensions),
            tenantId,
            embeddingModuleName: profile.Module,
            EmbeddingUsagePurposes.Memory,
            profile.Model,
            cancellationToken);
        return (vectorStore, rag);
    }

    /// <summary>The profile a read uses: the recorded one, else the policy or host default. Never records.</summary>
    private async Task<MemoryEmbeddingProfile> ProfileForReadAsync(string tenantId, CancellationToken cancellationToken)
        => _profiles is null
            ? HostProfile
            : (await _profiles.ResolveAsync(tenantId, forWrite: false, cancellationToken)).Profile;

    /// <inheritdoc />
    public bool SupportsAgentScope => true;

    /// <summary>
    /// The collection of the memories that are private to an agent. They are kept apart from the shared one because a store filter
    /// cannot ask for "no scope": a read that names no agent never opens this collection.
    /// </summary>
    private static string BuildScopedCollectionName(string tenantId, int generation)
        => BuildCollectionName(tenantId, generation) + "_scoped";

    /// <inheritdoc />
    public async Task SaveAsync(UserMemory memory, CancellationToken cancellationToken = default)
    {
        MemoryEmbeddingProfile profile;
        if (_profiles is null)
        {
            profile = HostProfile;
        }
        else
        {
            try
            {
                profile = (await _profiles.ResolveAsync(memory.TenantId, forWrite: true, cancellationToken)).Profile;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The durable embedding state is unreachable: the save is not lost, the vector write is queued.
                throw new MemoryVectorWriteDeferredException(MemoryVectorWriteDeferredException.StoreUnavailable, ex);
            }
        }

        await SaveToGenerationAsync(memory, profile, cancellationToken);
    }

    /// <inheritdoc />
    public async Task SaveToGenerationAsync(UserMemory memory, MemoryEmbeddingProfile profile, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(memory);
        ArgumentNullException.ThrowIfNull(profile);
        var collectionName = memory.AgentScope is null
            ? BuildCollectionName(memory.TenantId, profile.Generation)
            : BuildScopedCollectionName(memory.TenantId, profile.Generation);
        IVectorStore vectorStore;
        IRagService rag;
        try
        {
            (vectorStore, rag) = await ResolveStoreAsync(memory.TenantId, profile, cancellationToken);
            await EnsureCollectionAsync(vectorStore, collectionName, profile.Dimensions, cancellationToken);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or ModuleNotEnabledException or EmbeddingDimensionMismatchException))
        {
            throw new MemoryVectorWriteDeferredException(MemoryVectorWriteDeferredException.StoreUnavailable, ex);
        }

        // The embedding of a memory passes the budget check before the call. A used-up budget defers the vector write (the reason is
        // logged by the gate): the full-text tier of the composite still stores the memory and the write is queued for later.
        IAsyncDisposable hold;
        try
        {
            hold = await SupportingModelCalls.BeginAsync(_budgetGate, EmbeddingUsagePurpose.MemoryWrite, memory.Content.Length / 4 + 1, cancellationToken);
        }
        catch (SupportingCallBlockedException ex)
        {
            throw new MemoryVectorWriteDeferredException(MemoryVectorWriteDeferredException.BudgetBlocked, ex);
        }

        try
        {
            await using (hold)
            await rag.IngestAsync(
                collectionName,
                [
                    new RagDocument(
                        memory.Id,
                        memory.Content,
                        WithScope(memory.AgentScope, new Dictionary<string, object>
                        {
                            [MemoryMetadataKeys.MemoryId] = memory.Id,
                            [MemoryMetadataKeys.TenantId] = memory.TenantId.Trim(),
                            [MemoryMetadataKeys.UserId] = memory.UserId.Trim(),
                            [MemoryMetadataKeys.SessionId] = memory.SessionId,
                            [MemoryMetadataKeys.RunId] = memory.RunId,
                            [MemoryMetadataKeys.Category] = memory.Category,
                            [MemoryMetadataKeys.Importance] = memory.Importance,
                            [MemoryMetadataKeys.Reason] = memory.Reason,
                            [MemoryMetadataKeys.CreatedAt] = memory.CreatedAt.ToString("O"),
                            [MemoryMetadataKeys.Source] = "agent_tool",
                            [RagMetadataKeys.Importance] = memory.Importance,
                            [RagMetadataKeys.Title] = memory.Category,
                            [RagMetadataKeys.Description] = memory.Reason,
                            [MemoryMetadataKeys.References] = memory.References is not null
                                ? string.Join(",", memory.References)
                                : string.Empty
                        }))
                ],
                cancellationToken);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or ModuleNotEnabledException or EmbeddingDimensionMismatchException or MemoryVectorWriteDeferredException))
        {
            throw ex switch
            {
                SupportingCallBlockedException => new MemoryVectorWriteDeferredException(MemoryVectorWriteDeferredException.BudgetBlocked, ex),
                MemoryVectorStoreWriteException => new MemoryVectorWriteDeferredException(MemoryVectorWriteDeferredException.StoreUnavailable, ex.InnerException),
                _ => new MemoryVectorWriteDeferredException(MemoryVectorWriteDeferredException.ProviderError, ex)
            };
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<MemorySearchResult>> SearchAsync(
        string tenantId,
        string userId,
        string query,
        string? sessionId,
        int limit,
        CancellationToken cancellationToken = default)
        => SearchVisibleAsync(tenantId, userId, query, sessionId, limit, agentScope: null, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<MemorySearchResult>> SearchVisibleAsync(
        string tenantId,
        string userId,
        string query,
        string? sessionId,
        int limit,
        string? agentScope,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        var profile = await ProfileForReadAsync(tenantId, cancellationToken);
        var shared = BuildCollectionName(tenantId, profile.Generation);
        var former = BuildUserCollectionName(tenantId, userId, profile.Generation);
        var (vectorStore, rag) = await ResolveStoreAsync(tenantId, profile, cancellationToken);
        // A read never creates a collection: a tenant that never saved a memory has none, and that is "no result".
        var sources = new List<(string Collection, Dictionary<string, object> Filter)>(3);
        if (await CollectionExistsAsync(vectorStore, shared, cancellationToken)) sources.Add((shared, OwnerFilter(tenantId, userId)));
        if (await vectorStore.GetCollectionInfoAsync(former, cancellationToken) is not null) sources.Add((former, []));
        if (agentScope is not null)
        {
            var scoped = BuildScopedCollectionName(tenantId, profile.Generation);
            if (await CollectionExistsAsync(vectorStore, scoped, cancellationToken))
            {
                sources.Add((scoped, WithScope(agentScope, OwnerFilter(tenantId, userId))));
            }
        }
        if (sources.Count == 0)
        {
            return [];
        }

        // The embedding of the query passes the budget check before the call: a used-up budget skips the semantic tier.
        IAsyncDisposable hold;
        try
        {
            hold = await SupportingModelCalls.BeginAsync(_budgetGate, EmbeddingUsagePurpose.MemorySearch, query.Length / 4 + 1, cancellationToken);
        }
        catch (SupportingCallBlockedException)
        {
            return [];
        }

        var results = new List<RagQueryResult>();
        var searchLimit = Math.Clamp(limit, 1, MemoryRetrievalLimits.MaxTopKPerBackend);
        await using (hold)
        {
            // Importance is applied once, by the ranking strategy: a service that can score without it does so, so the vector score
            // does not count the importance of the memory a second time. Another service keeps its own score.
            foreach (var (collection, filter) in sources)
            {
                if (!string.IsNullOrWhiteSpace(sessionId)) filter[MemoryMetadataKeys.SessionId] = sessionId.Trim();
                results.AddRange(rag is IRagProfiledSearch profiled
                    ? await profiled.SearchAsync(collection, query, filter.Count == 0 ? null : filter, searchLimit, RagScoreProfile.SemanticOnly, cancellationToken)
                    : filter.Count == 0
                        ? await rag.SearchAsync(collection, query, searchLimit, cancellationToken)
                        : await rag.SearchAsync(collection, query, filter, searchLimit, cancellationToken));
            }
        }

        // A memory written again into the shared collection can still be in the former one: the better score wins.
        return results.Select(MapResult)
            .OrderByDescending(result => result.Score)
            .DistinctBy(result => result.Id, StringComparer.Ordinal)
            .Take(searchLimit)
            .ToArray();
    }

    /// <summary>
    /// Removes the memory's point from every generation that can hold it: the active one, the target of a re-embedding that is not finished
    /// and the generations waiting to be dropped (the old one after a switch, the target of a cancelled run). A failure in one generation
    /// does not stop the others; the first failure is rethrown once every generation was tried. The delete goes through the vector store
    /// itself, never through an embedding service, so it does not depend on the embedding module being enabled.
    /// </summary>
    public async Task<bool> DeleteAsync(
        string tenantId,
        string userId,
        string memoryId,
        CancellationToken cancellationToken = default)
    {
        var generations = await ResolveDeleteGenerationsAsync(tenantId, cancellationToken);
        var anyDeleted = false;
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? failure = null;
        foreach (var generation in generations)
        {
            try
            {
                anyDeleted |= await DeleteFromAsync(tenantId, userId, memoryId, generation, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failure ??= System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
            }
        }

        failure?.Throw();
        return anyDeleted;
    }

    /// <summary>The generations that can hold a memory of the tenant: the active one, the re-embedding target and the ones waiting to be dropped.</summary>
    private async Task<SortedSet<int>> ResolveDeleteGenerationsAsync(string tenantId, CancellationToken cancellationToken)
    {
        var generations = new SortedSet<int>();
        if (_profiles is null)
        {
            generations.Add(HostProfile.Generation);
            return generations;
        }

        var resolution = await _profiles.ResolveFreshAsync(tenantId, cancellationToken);
        generations.Add(resolution.Profile.Generation);
        if (resolution.RunTarget is { } target)
        {
            generations.Add(target.Generation);
        }

        foreach (var other in resolution.OtherGenerations ?? [])
        {
            generations.Add(other);
        }

        return generations;
    }

    /// <summary>
    /// Removes every point of the user from every generation that can hold one, so a point that no audit entry names does not
    /// survive the erasure of the user. Returns the number of generations cleaned. A failure in one generation does not
    /// stop the others; the first failure is rethrown once every generation was tried.
    /// </summary>
    public async Task<int> DeleteAllForUserAsync(
        string tenantId, string userId, CancellationToken cancellationToken = default)
    {
        var generations = await ResolveDeleteGenerationsAsync(tenantId, cancellationToken);
        var removed = 0;
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? failure = null;
        foreach (var generation in generations)
        {
            try
            {
                await DeleteGenerationAsync(tenantId, userId, generation, cancellationToken);
                removed++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failure ??= System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
            }
        }

        failure?.Throw();
        return removed;
    }

    /// <summary>The vector store of the tenant, without an embedding service: a delete needs none (and must work when the embedding module was disabled).</summary>
    private async Task<IVectorStore> ResolveRawStoreAsync(string tenantId, CancellationToken cancellationToken)
        => _vectorStoreResolver is null
            ? _vectorStore
            : await _vectorStoreResolver.ResolveAsync(tenantId, "memory", cancellationToken);

    private async Task<bool> DeleteFromAsync(
        string tenantId, string userId, string memoryId, int generation, CancellationToken cancellationToken)
    {
        var former = BuildUserCollectionName(tenantId, userId, generation);
        var vectorStore = await ResolveRawStoreAsync(tenantId, cancellationToken);

        // The vector store's delete is a no-op for an unknown id, so existence is read first (an unknown collection holds no point and is no
        // error, so a generation that was never created or is already dropped costs no collection). In the shared collection the
        // point must also belong to the user.
        var deleted = false;
        foreach (var shared in new[] { BuildCollectionName(tenantId, generation), BuildScopedCollectionName(tenantId, generation) })
        {
            var points = await vectorStore.GetPointsAsync(shared, [memoryId], includeVectors: false, cancellationToken);
            if (points.Any(point => point.Metadata.TryGetValue(MemoryMetadataKeys.UserId, out var owner)
                    && string.Equals(owner?.ToString(), userId.Trim(), StringComparison.Ordinal)))
            {
                await vectorStore.DeleteAsync(shared, memoryId, cancellationToken);
                deleted = true;
            }
        }

        if ((await vectorStore.GetPointsAsync(former, [memoryId], includeVectors: false, cancellationToken)).Count > 0)
        {
            await vectorStore.DeleteAsync(former, memoryId, cancellationToken);
            deleted = true;
        }

        return deleted;
    }

    private const string AgentScopeMetadataKey = "agentScope";

    private static Dictionary<string, object> WithScope(string? agentScope, Dictionary<string, object> metadata)
    {
        if (agentScope is not null) metadata[AgentScopeMetadataKey] = agentScope;
        return metadata;
    }

    private static Dictionary<string, object> OwnerFilter(string tenantId, string userId) => new()
    {
        [MemoryMetadataKeys.TenantId] = tenantId.Trim(),
        [MemoryMetadataKeys.UserId] = userId.Trim()
    };

    /// <inheritdoc />
    public async Task DeleteGenerationAsync(
        string tenantId, string userId, int generation, CancellationToken cancellationToken = default)
    {
        var vectorStore = await ResolveRawStoreAsync(tenantId, cancellationToken);
        foreach (var shared in new[] { BuildCollectionName(tenantId, generation), BuildScopedCollectionName(tenantId, generation) })
        {
            if (await vectorStore.GetCollectionInfoAsync(shared, cancellationToken) is not null)
            {
                await vectorStore.DeleteByFilterAsync(shared, OwnerFilter(tenantId, userId), cancellationToken);
            }
        }

        await vectorStore.DeleteCollectionAsync(BuildUserCollectionName(tenantId, userId, generation), cancellationToken);
    }

    /// <inheritdoc />
    public async Task DeleteTenantGenerationAsync(string tenantId, int generation, CancellationToken cancellationToken = default)
    {
        var shared = BuildCollectionName(tenantId, generation);
        var vectorStore = await ResolveRawStoreAsync(tenantId, cancellationToken);
        await vectorStore.DeleteCollectionAsync(shared, cancellationToken);

        // The creation of the collection is remembered per name: a later write into this name must create it again.
        EnsuredIn(vectorStore).TryRemove(shared, out _);

        var scoped = BuildScopedCollectionName(tenantId, generation);
        if (await vectorStore.GetCollectionInfoAsync(scoped, cancellationToken) is not null)
        {
            await vectorStore.DeleteCollectionAsync(scoped, cancellationToken);
        }

        EnsuredIn(vectorStore).TryRemove(scoped, out _);
    }

    /// <inheritdoc />
    public async Task<bool?> ExistsAsync(
        string tenantId,
        string userId,
        string memoryId,
        CancellationToken cancellationToken = default)
    {
        var profile = await ProfileForReadAsync(tenantId, cancellationToken);
        var shared = BuildCollectionName(tenantId, profile.Generation);
        var former = BuildUserCollectionName(tenantId, userId, profile.Generation);
        var (vectorStore, _) = await ResolveStoreAsync(tenantId, profile, cancellationToken);
        var filter = OwnerFilter(tenantId, userId);
        filter[MemoryMetadataKeys.MemoryId] = memoryId;
        if (await CollectionExistsAsync(vectorStore, shared, cancellationToken)
            && await ProbeAsync(vectorStore, shared, profile.Dimensions, filter, cancellationToken))
        {
            return true;
        }

        return await vectorStore.GetCollectionInfoAsync(former, cancellationToken) is not null
            && await ProbeAsync(
                vectorStore, former, profile.Dimensions,
                new Dictionary<string, object> { [MemoryMetadataKeys.MemoryId] = memoryId }, cancellationToken);
    }

    // A filtered search with an arbitrary probe vector and the lowest cosine floor returns the point when it is there.
    // In the shared collection the filter names the owner, so another user's or tenant's memory is never found.
    private static async Task<bool> ProbeAsync(
        IVectorStore vectorStore,
        string collectionName,
        int dimensions,
        Dictionary<string, object> filter,
        CancellationToken cancellationToken)
    {
        var probe = new float[dimensions];
        probe[0] = 1f;
        var existing = await vectorStore.SearchAsync(
            collectionName,
            new VectorSearchParams(
                probe,
                Limit: 1,
                MinScore: -1.0,
                Filter: filter),
            cancellationToken);
        return existing.Count > 0;
    }

    /// <summary>
    /// The collection the memories of a tenant live in: <c>lari_memory_t_&lt;hash32&gt;</c> for generation 0 and
    /// <c>lari_memory_t_&lt;hash32&gt;_g&lt;N&gt;</c> for a later generation, so the vectors of two embedding models never share a collection.
    /// </summary>
    public static string BuildCollectionName(string tenantId, int generation = 0)
        => Name("lari_memory_t_", tenantId.Trim(), generation);

    /// <summary>
    /// The collection one user had to themselves before memories shared the tenant's collection. Nothing is written there any more;
    /// it is still read and erased.
    /// </summary>
    public static string BuildUserCollectionName(string tenantId, string userId, int generation = 0)
        => Name("lari_memory_", $"{tenantId.Trim()}\n{userId.Trim()}", generation);

    private static string Name(string prefix, string identity, int generation)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(generation);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant()[..32];
        return generation == 0 ? $"{prefix}{hash}" : $"{prefix}{hash}_g{generation}";
    }

    private async Task<bool> CollectionExistsAsync(
        IVectorStore vectorStore, string collectionName, CancellationToken cancellationToken)
    {
        if (EnsuredIn(vectorStore).TryGetValue(collectionName, out var ensured) && ensured.Value.IsCompletedSuccessfully)
        {
            return true;
        }

        return await vectorStore.GetCollectionInfoAsync(collectionName, cancellationToken) is not null;
    }

    private async Task EnsureCollectionAsync(
        IVectorStore vectorStore,
        string collectionName,
        int dimensions,
        CancellationToken cancellationToken)
    {
        // The collection name carries the generation, so each generation is created once with its own length.
        var cache = EnsuredIn(vectorStore);
        var ensured = cache.GetOrAdd(
            collectionName,
            _ => new Lazy<Task>(() => CreateCollectionAsync(vectorStore, collectionName, dimensions)));
        var task = ensured.Value;
        try
        {
            await task.WaitAsync(cancellationToken);
        }
        catch when (task.IsFaulted)
        {
            // A failed creation must not stay cached: drop it so the next call retries.
            cache.TryRemove(
                new KeyValuePair<string, Lazy<Task>>(collectionName, ensured));
            throw;
        }
    }

    private static async Task CreateCollectionAsync(IVectorStore vectorStore, string collectionName, int dimensions)
    {
        // The creation is shared by every caller, so it is not tied to one caller's token.
        await vectorStore.CreateCollectionAsync(
            collectionName,
            dimensions,
            cancellationToken: CancellationToken.None);
    }

    private static MemorySearchResult MapResult(RagQueryResult result)
    {
        var metadata = result.Metadata;
        DateTimeOffset? createdAt = DateTimeOffset.TryParse(
            GetMetadata(metadata, MemoryMetadataKeys.CreatedAt),
            out var parsedCreatedAt)
            ? parsedCreatedAt
            : null;
        return new MemorySearchResult(
            GetMetadata(metadata, MemoryMetadataKeys.MemoryId),
            result.Content,
            result.Score,
            GetMetadata(metadata, MemoryMetadataKeys.SessionId),
            GetMetadata(metadata, MemoryMetadataKeys.Category),
            GetIntMetadata(metadata, MemoryMetadataKeys.Importance, 3),
            GetMetadata(metadata, MemoryMetadataKeys.Reason),
            createdAt,
            null)
        {
            AgentScope = metadata.TryGetValue(AgentScopeMetadataKey, out var agentScope) ? agentScope?.ToString() : null
        };
    }

    private static string GetMetadata(IDictionary<string, object> metadata, string key)
        => metadata.TryGetValue(key, out var value)
            ? value?.ToString() ?? string.Empty
            : string.Empty;

    private static int GetIntMetadata(IDictionary<string, object> metadata, string key, int fallback)
        => int.TryParse(GetMetadata(metadata, key), out var value)
            ? value
            : fallback;
}

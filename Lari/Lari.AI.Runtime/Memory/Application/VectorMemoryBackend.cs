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
/// active.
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
    // One create-once task per collection name. Collection names are hashes of
    // tenant and user, so this is bounded by the number of memory owners rather
    // than by operations, and no per-user lock object is retained.
    private readonly ConcurrentDictionary<string, Lazy<Task>> _ensuredCollections = new(StringComparer.Ordinal);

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
        var collectionName = BuildCollectionName(memory.TenantId, memory.UserId, profile.Generation);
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
                        new Dictionary<string, object>
                        {
                            [MemoryMetadataKeys.MemoryId] = memory.Id,
                            [MemoryMetadataKeys.TenantId] = memory.TenantId,
                            [MemoryMetadataKeys.UserId] = memory.UserId,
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
                        })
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
    public async Task<IReadOnlyList<MemorySearchResult>> SearchAsync(
        string tenantId,
        string userId,
        string query,
        string? sessionId,
        int limit,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        var profile = await ProfileForReadAsync(tenantId, cancellationToken);
        var collectionName = BuildCollectionName(tenantId, userId, profile.Generation);
        var (vectorStore, rag) = await ResolveStoreAsync(tenantId, profile, cancellationToken);
        await EnsureCollectionAsync(vectorStore, collectionName, profile.Dimensions, cancellationToken);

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

        IReadOnlyList<RagQueryResult> results;
        var searchLimit = Math.Clamp(limit, 1, MemoryRetrievalLimits.MaxTopKPerBackend);
        IDictionary<string, object>? filter = string.IsNullOrWhiteSpace(sessionId)
            ? null
            : new Dictionary<string, object> { [MemoryMetadataKeys.SessionId] = sessionId.Trim() };
        await using (hold)
        {
            // Importance is applied once, by the ranking strategy: a service that can score without it does so, so the vector score
            // does not count the importance of the memory a second time. Another service keeps its own score.
            results = rag is IRagProfiledSearch profiled
                ? await profiled.SearchAsync(collectionName, query, filter, searchLimit, RagScoreProfile.SemanticOnly, cancellationToken)
                : filter is null
                    ? await rag.SearchAsync(collectionName, query, searchLimit, cancellationToken)
                    : await rag.SearchAsync(collectionName, query, filter, searchLimit, cancellationToken);
        }
        return results.Select(MapResult).ToArray();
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
        var generations = new SortedSet<int>();
        if (_profiles is null)
        {
            generations.Add(HostProfile.Generation);
        }
        else
        {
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
        }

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

    /// <summary>The vector store of the tenant, without an embedding service: a delete needs none (and must work when the embedding module was disabled).</summary>
    private async Task<IVectorStore> ResolveRawStoreAsync(string tenantId, CancellationToken cancellationToken)
        => _vectorStoreResolver is null
            ? _vectorStore
            : await _vectorStoreResolver.ResolveAsync(tenantId, "memory", cancellationToken);

    private async Task<bool> DeleteFromAsync(
        string tenantId, string userId, string memoryId, int generation, CancellationToken cancellationToken)
    {
        var collectionName = BuildCollectionName(tenantId, userId, generation);
        var vectorStore = await ResolveRawStoreAsync(tenantId, cancellationToken);

        // The vector store's delete is a no-op for an unknown id, so existence is read first (an unknown collection holds no point and is no
        // error, so a generation that was never created or is already dropped costs no collection).
        var points = await vectorStore.GetPointsAsync(collectionName, [memoryId], includeVectors: false, cancellationToken);
        if (points.Count == 0)
        {
            return false;
        }

        await vectorStore.DeleteAsync(collectionName, memoryId, cancellationToken);
        return true;
    }

    /// <inheritdoc />
    public async Task DeleteGenerationAsync(
        string tenantId, string userId, int generation, CancellationToken cancellationToken = default)
    {
        var collectionName = BuildCollectionName(tenantId, userId, generation);
        var vectorStore = await ResolveRawStoreAsync(tenantId, cancellationToken);
        await vectorStore.DeleteCollectionAsync(collectionName, cancellationToken);

        // The creation of the collection is remembered per name: a later write into this name must create it again.
        _ensuredCollections.TryRemove(collectionName, out _);
    }

    /// <inheritdoc />
    public async Task<bool?> ExistsAsync(
        string tenantId,
        string userId,
        string memoryId,
        CancellationToken cancellationToken = default)
    {
        var profile = await ProfileForReadAsync(tenantId, cancellationToken);
        var collectionName = BuildCollectionName(tenantId, userId, profile.Generation);
        var (vectorStore, _) = await ResolveStoreAsync(tenantId, profile, cancellationToken);
        await EnsureCollectionAsync(vectorStore, collectionName, profile.Dimensions, cancellationToken);
        return await ProbeAsync(vectorStore, collectionName, profile.Dimensions, memoryId, cancellationToken);
    }

    // A filtered search with an arbitrary probe vector and the lowest cosine floor returns the point when it is there.
    // The collection belongs to one owner, so another user's or tenant's memory is never found.
    private static async Task<bool> ProbeAsync(
        IVectorStore vectorStore,
        string collectionName,
        int dimensions,
        string memoryId,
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
                Filter: new Dictionary<string, object> { [MemoryMetadataKeys.MemoryId] = memoryId }),
            cancellationToken);
        return existing.Count > 0;
    }

    /// <summary>The collection of generation 0 of a user (the first profile of the tenant).</summary>
    public static string BuildCollectionName(string tenantId, string userId)
        => BuildCollectionName(tenantId, userId, 0);

    /// <summary>
    /// <c>lari_memory_&lt;hash32&gt;</c> for generation 0 and <c>lari_memory_&lt;hash32&gt;_g&lt;N&gt;</c> for a later generation, so the
    /// vectors of two embedding models never share a collection.
    /// </summary>
    public static string BuildCollectionName(string tenantId, string userId, int generation)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(generation);
        var identity = $"{tenantId.Trim()}\n{userId.Trim()}";
        var hash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(identity)))
            .ToLowerInvariant();
        return generation == 0 ? $"lari_memory_{hash[..32]}" : $"lari_memory_{hash[..32]}_g{generation}";
    }

    private async Task EnsureCollectionAsync(
        IVectorStore vectorStore,
        string collectionName,
        int dimensions,
        CancellationToken cancellationToken)
    {
        // The collection name carries the generation, so each generation is created once with its own length.
        var ensured = _ensuredCollections.GetOrAdd(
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
            _ensuredCollections.TryRemove(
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
            null);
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

using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Graph;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Memory.Vector;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Runtime.Memory.Ranking;
using Lari.AI.Runtime.Memory.Vector;
using Microsoft.Extensions.Logging;
using System.Security.Cryptography;
using System.Text;

namespace Lari.AI.Runtime.Memory.Application;

/// <summary>
/// <see cref="IMemoryService"/> implementation that fans out to every
/// currently-active <see cref="IMemoryBackend"/> for the tenant, merging
/// search results across them. Owns everything a backend does not:
/// input validation, governance policy (<see cref="IMemoryPolicyStore"/>),
/// and audit recording (<see cref="IMemoryAuditStore"/>) — applied once per
/// logical operation regardless of how many backends participate.
///
/// Backend activation, per call:
/// - A backend with <see cref="IMemoryBackend.RequiredCategory"/> of
///   <see langword="null"/> (e.g. the full-text tier) is always active —
///   this is what makes memory work with zero optional modules enabled.
/// - A backend with a category (e.g. the vector tier, requiring
///   <see cref="ModuleCategory.VectorStorage"/>) is active only if at least
///   one module of that category is registered <em>and</em> enabled for the
///   tenant — same category-based check <c>RagModuleGuard</c> already uses
///   for RAG.
///
/// Save: input is validated (text over its limit is rejected, importance must be 1 to 5), a memory with the same normalized
/// content already held in a full-text tier is returned instead of stored again, then the memory is written to the backends in
/// turn. If a backend fails, the backends that this attempt wrote are cleaned up on a best-effort basis and the call throws. The
/// vector tier is the exception: its failure never fails the save, the write is queued for retry and the memory stays searchable
/// through the full-text tier meanwhile.
///
/// Search: the active tiers are queried concurrently, a tier that throws is skipped, results below the policy minimum score are dropped,
/// the ranker of the policy strategy merges them, the optional graph recall and cross-encoder rerank run on the whole pool, and only
/// then the list is cut to the smaller of the requested limit and the policy top-K. A strategy without a registered ranker, and graph
/// boosting while the graph recall is off, degrade to score merge and are counted in a metric.
///
/// Delete and erase reach every registered backend, active or not, and throw <see cref="MemoryEraseIncompleteException"/> when a tier
/// could not be cleaned, leaving the audit entry live so the call can be repeated.
/// </summary>
public sealed class CompositeMemoryService : IMemoryService
{
    private const int MaximumContentLength = 4_000;
    private const int MaximumQueryLength = 4_000;

    private readonly IReadOnlyList<IMemoryWriteGuard> _writeGuards;
    private readonly Lari.AI.Core.Identity.Ports.IUserPreferencesStore? _preferences;
    private readonly IReadOnlyList<IMemoryBackend> _backends;
    private readonly IMemoryPolicyStore? _policyStore;
    private readonly IMemoryAuditStore? _auditStore;
    private readonly MemorySearchAuditOptions _searchAudit;
    private readonly MemorySearchAuditQueue? _searchAuditQueue;
    private readonly IModuleRegistry? _moduleRegistry;
    private readonly IModuleEnablementStore? _moduleEnablementStore;
    private readonly IMemoryRankingPolicyStore? _rankingPolicyStore;
    private readonly IReadOnlyList<IMemoryResultRanker> _rankers;
    private readonly IMemoryConfigResolver? _configResolver;
    private readonly MemoryRerankerAdapter? _reranker;
    private readonly ILogger<CompositeMemoryService>? _logger;
    private readonly IAgentRegistry? _agentRegistry;
    private readonly IAgentKnowledgeBaseResolver? _knowledgeBases;
    private readonly IMemoryGraphSaveHook? _graphSaveHook;
    private readonly IMemoryGraphErasure? _graphErasure;
    private readonly IMemoryGraphRecall? _graphRecall;
    private readonly IMemoryRerankerProvider? _rerankerProvider;
    private readonly IMemoryVectorJobQueue? _vectorJobQueue;
    private readonly IMemoryVectorJobStore? _vectorJobStore;
    private readonly IMemoryEmbeddingProfileResolver? _embeddingProfiles;

    /// <summary>Creates the service over the memory backends.</summary>
    public CompositeMemoryService(
        IEnumerable<IMemoryBackend> backends,
        IMemoryPolicyStore? policyStore = null,
        IMemoryAuditStore? auditStore = null,
        IModuleRegistry? moduleRegistry = null,
        IModuleEnablementStore? moduleEnablementStore = null,
        IMemoryRankingPolicyStore? rankingPolicyStore = null,
        IEnumerable<IMemoryResultRanker>? rankers = null,
        IMemoryConfigResolver? configResolver = null,
        MemoryRerankerAdapter? reranker = null,
        ILogger<CompositeMemoryService>? logger = null,
        IAgentRegistry? agentRegistry = null,
        IMemoryGraphSaveHook? graphSaveHook = null,
        IMemoryGraphErasure? graphErasure = null,
        IMemoryGraphRecall? graphRecall = null,
        IMemoryRerankerProvider? rerankerProvider = null,
        IMemoryVectorJobQueue? vectorJobQueue = null,
        IMemoryVectorJobStore? vectorJobStore = null,
        IMemoryEmbeddingProfileResolver? embeddingProfiles = null,
        MemorySearchAuditOptions? searchAudit = null,
        IEnumerable<IMemoryWriteGuard>? writeGuards = null,
        IAgentKnowledgeBaseResolver? knowledgeBases = null,
        MemorySearchAuditQueue? searchAuditQueue = null,
        Lari.AI.Core.Identity.Ports.IUserPreferencesStore? preferences = null)
    {
        _preferences = preferences;
        _searchAuditQueue = searchAuditQueue;
        _knowledgeBases = knowledgeBases;
        _writeGuards = writeGuards?.ToArray() ?? [];
        _searchAudit = searchAudit ?? new MemorySearchAuditOptions();
        _backends = backends.ToArray();
        if (_backends.Count == 0)
        {
            throw new InvalidOperationException(
                "CompositeMemoryService requires at least one IMemoryBackend to be registered.");
        }

        _policyStore = policyStore;
        _auditStore = auditStore;
        _moduleRegistry = moduleRegistry;
        _moduleEnablementStore = moduleEnablementStore;
        _rankingPolicyStore = rankingPolicyStore;
        _rankers = rankers?.ToArray() ?? [];
        _configResolver = configResolver;
        _reranker = reranker;
        _logger = logger;
        _agentRegistry = agentRegistry;
        _graphSaveHook = graphSaveHook;
        _graphErasure = graphErasure;
        _graphRecall = graphRecall;
        _rerankerProvider = rerankerProvider;
        _vectorJobStore = vectorJobStore;
        _vectorJobQueue = vectorJobQueue ?? vectorJobStore;
        _embeddingProfiles = embeddingProfiles;
    }

    private async Task<IReadOnlyList<IMemoryBackend>> GetActiveBackendsAsync(
        string tenantId,
        IReadOnlySet<MemoryTierKind>? activeTiers,
        CancellationToken cancellationToken)
    {
        if (_moduleRegistry is null || _moduleEnablementStore is null)
        {
            // No module enforcement wired: every backend is considered
            // active, matching the previous always-on behavior for hosts
            // that don't configure it.
            return _backends.Where(backend =>
                activeTiers is null
                || ToTier(backend.RequiredCategory) is { } tier
                    && activeTiers.Contains(tier)).ToArray();
        }

        var active = new List<IMemoryBackend>(_backends.Count);
        foreach (var backend in _backends)
        {
            if (activeTiers is not null)
            {
                var tier = ToTier(backend.RequiredCategory);
                if (tier is null || !activeTiers.Contains(tier.Value))
                {
                    continue;
                }
            }

            if (backend.RequiredCategory is null)
            {
                active.Add(backend);
                continue;
            }

            var categoryModules = _moduleRegistry.ListRegistered()
                .Where(module => module.Category == backend.RequiredCategory)
                .ToArray();
            if (categoryModules.Length == 0)
            {
                // No module of that category is wired into this host at
                // all — the backend has nothing to run against.
                continue;
            }

            foreach (var module in categoryModules)
            {
                var record = await _moduleEnablementStore.GetAsync(tenantId, module.Name, cancellationToken);
                if (record.IsEnabled)
                {
                    active.Add(backend);
                    break;
                }
            }
        }

        return active;
    }

    /// <summary>
    /// Throws <see cref="LariErrorCategory.PolicyDenied"/> when the tenant has
    /// explicitly disabled long-term memory (memory writes are policy-driven).
    /// Absent a configured policy store, memory stays
    /// enabled — matching the previous always-on behavior.
    /// </summary>
    private async Task<MemoryGovernancePolicy?> EnsureEnabledAsync(string tenantId, AgentId? agentId, CancellationToken cancellationToken)
    {
        if (_policyStore is null)
        {
            return null;
        }

        var policy = await _policyStore.GetAsync(tenantId, agentId, cancellationToken);
        if (!policy.IsEnabled)
        {
            throw new LariException(
                LariErrorCategory.PolicyDenied,
                agentId is null
                    ? "Long-term memory is disabled for this tenant."
                    : "Long-term memory is disabled for this agent by policy.");
        }

        return policy;
    }

    private void EnsureWritable(string tenantId, string userId, string content, string reason, IReadOnlyList<string>? tags)
    {
        if (_writeGuards.Count == 0)
        {
            return;
        }

        var texts = new List<string> { content, reason };
        if (tags is not null)
        {
            texts.AddRange(tags);
        }

        foreach (var guard in _writeGuards)
        {
            foreach (var text in texts)
            {
                if (guard.FindViolation(tenantId, userId, text) is { } violation)
                {
                    throw new LariException(LariErrorCategory.PolicyDenied, violation);
                }
            }
        }
    }

    /// <inheritdoc />
    public async Task<UserMemory> SaveAsync(
        string tenantId,
        string userId,
        SaveMemoryCommand command,
        AgentId? agentId = null,
        CancellationToken cancellationToken = default)
    {
        ValidateIdentity(tenantId, userId);
        // The embedding of the memory (and any model call of a backend) is billed to this user, session, run and agent.
        using var usageScope = ModelCallUsageScope.Begin(new ModelCallAttribution(
            tenantId, userId, command?.SessionId, command?.RunId, agentId?.Value.ToString(), "memory"));
        var governance = await EnsureEnabledAsync(tenantId, agentId, cancellationToken);
        var scope = governance?.Scope == MemoryScope.Agent ? MemoryVisibility.ScopeOf(agentId) : null;
        ArgumentNullException.ThrowIfNull(command);
        var content = NormalizeRequired(command.Content, MaximumContentLength, nameof(command.Content));
        var sessionId = NormalizeRequired(command.SessionId, 128, nameof(command.SessionId));
        var runId = NormalizeRequired(command.RunId, 128, nameof(command.RunId));
        var category = NormalizeRequired(command.Category, 64, nameof(command.Category));
        var reason = NormalizeRequired(command.Reason, 500, nameof(command.Reason));
        var tags = MemoryTags.Normalize(command.Tags);
        var choices = await MemoryUserChoices.ReadAsync(_preferences, tenantId.Trim(), userId.Trim(), cancellationToken);
        if (!choices.Remembers(sessionId))
        {
            throw new LariException(
                LariErrorCategory.PolicyDenied,
                choices.Paused
                    ? "The user paused their memory: nothing is remembered until they resume it in Preferences."
                    : "The user asked not to remember this conversation.");
        }

        EnsureWritable(tenantId.Trim(), userId.Trim(), content, reason, tags);
        if (command.Importance is < 1 or > 5)
        {
            throw new ArgumentOutOfRangeException(
                nameof(command.Importance), "Memory importance must be between 1 and 5.");
        }

        // The active tiers of the resolved policy are honoured on write: the full-text tier is always written, the vector and graph
        // tiers only when the policy lists them (and their module is enabled for the tenant).
        IReadOnlySet<MemoryTierKind>? writeTiers = null;
        if (_configResolver is not null)
        {
            var writeConfig = await _configResolver.ResolveAsync(tenantId, agentId, cancellationToken);
            var tiers = writeConfig.ActiveTiers.ToHashSet();
            tiers.Add(MemoryTierKind.FullText);
            writeTiers = tiers;
        }

        var backends = await GetActiveBackendsAsync(
            tenantId,
            writeTiers,
            cancellationToken);
        if (scope is not null)
        {
            // A tier that does not apply the scope would hand the memory to every agent: it is not written there.
            backends = backends.Where(backend => backend.SupportsAgentScope).ToArray();
            if (!backends.Any(backend => backend.RequiredCategory is null))
            {
                throw new LariException(
                    LariErrorCategory.PolicyDenied,
                    "The memory policy keeps this agent's memories private, and the memory store of this host cannot do that.");
            }
        }

        // The duplicate check and the write run under one lock per user and content, so two saves of the same fact at the same
        // time cannot both miss the check.
        using var contentLock = await LockContentAsync(tenantId.Trim(), userId.Trim(), content, cancellationToken);
        var duplicate = await FindDuplicateAsync(backends, tenantId.Trim(), userId.Trim(), content, scope, cancellationToken);
        if (duplicate is not null)
        {
            // A memory that is stored but has no audit entry (the audit write of an earlier save failed) is audited now: without the
            // entry it is recalled for ever but never listed, browsed, swept for retention or erased.
            await EnsureAuditedAsync(duplicate, agentId, cancellationToken);
            // A retry of this very call finds its own memory: that is not a second save.
            if (!string.IsNullOrWhiteSpace(command.IdempotencyKey)
                && duplicate.Id == CreateMemoryId(tenantId, userId, command.IdempotencyKey))
            {
                return duplicate;
            }

            return await MergeDuplicateAsync(duplicate, command.Importance, tags, agentId, cancellationToken);
        }

        var memory = new UserMemory(
            CreateMemoryId(tenantId, userId, command.IdempotencyKey),
            content,
            tenantId.Trim(),
            userId.Trim(),
            sessionId,
            runId,
            category,
            command.Importance,
            reason,
            DateTimeOffset.UtcNow,
            Tags: tags)
        {
            AgentScope = scope
        };

        // backends are written to sequentially with
        // no cross-store transaction (there isn't one — full-text is Mongo,
        // vector may be Qdrant, graph may be Neo4j). If a later backend fails,
        // compensate by deleting the memory from every backend that already
        // succeeded, instead of leaving it silently inconsistent across tiers.
        // Compensation itself is best-effort (a backend can be down for the
        // same reason the write failed); a compensation failure is logged, not
        // thrown, so the caller still sees the original save failure.
        // An idempotent retry writes the same id again, and a backend may already hold the memory from an earlier
        // successful attempt. Only the backends where this attempt created the memory are compensated; a backend
        // that already held it (or cannot tell) keeps it, so a failed retry never removes an earlier attempt's memory.
        var isKeyed = !string.IsNullOrWhiteSpace(command.IdempotencyKey);
        var savedBackends = new List<IMemoryBackend>(backends.Count);
        var createdBackends = new List<IMemoryBackend>(backends.Count);
        // The vector tier is the one tier whose failure does not fail the save: the memory stays in the full-text tier and the vector
        // write is queued (the outbox), so a provider outage or a used-up budget never loses a memory or leaves it out of the tier for good.
        var vectorTierActive = backends.Any(backend => backend is VectorMemoryBackend);
        Exception? vectorFailure = null;
        try
        {
            foreach (var backend in backends)
            {
                var createdHere = !isKeyed
                    || await ExistsAsync(backend, memory, cancellationToken) == false;
                try
                {
                    await backend.SaveAsync(memory, cancellationToken);
                }
                catch (Exception ex) when (backend is VectorMemoryBackend && ex is not OperationCanceledException)
                {
                    vectorFailure = ex;
                    continue;
                }

                savedBackends.Add(backend);
                if (createdHere)
                {
                    createdBackends.Add(backend);
                }
            }
        }
        catch (DuplicateMemoryException)
        {
            // Another replica stored the same content between the duplicate check and this write: its memory is the answer.
            foreach (var createdBackend in createdBackends)
            {
                await createdBackend.DeleteAsync(memory.TenantId, memory.UserId, memory.Id, CancellationToken.None);
            }

            var winner = await FindDuplicateAsync(backends, memory.TenantId, memory.UserId, memory.Content, scope, cancellationToken);
            if (winner is null)
            {
                throw;
            }

            await EnsureAuditedAsync(winner, agentId, cancellationToken);
            return winner with { AlreadyExisted = true };
        }
        catch (Exception ex) when (savedBackends.Count > 0)
        {
            foreach (var createdBackend in createdBackends)
            {
                try
                {
                    await createdBackend.DeleteAsync(memory.TenantId, memory.UserId, memory.Id, CancellationToken.None);
                }
                catch (Exception compensationEx)
                {
                    _logger?.LogWarning(
                        compensationEx,
                        "Failed to compensate a partially-saved memory {MemoryId} on backend {BackendName} " +
                        "after a save failure on another backend; the memory may be left inconsistent across tiers.",
                        memory.Id,
                        createdBackend.BackendName);
                }
            }

            // A configuration error with its own clear message (both lengths named) is not hidden behind the generic wrapper.
            if (ex is EmbeddingDimensionMismatchException)
            {
                throw;
            }

            throw new InvalidOperationException(
                $"Failed to save memory to backend after {savedBackends.Count} of {backends.Count} backend(s) " +
                $"already succeeded; {createdBackends.Count} backend(s) created by this attempt were compensated (best-effort).", ex);
        }

        var agentName = agentId is null ? null : await ResolveAgentNameAsync(agentId, memory.TenantId, cancellationToken);
        if (vectorTierActive)
        {
            await QueueVectorWritesAsync(memory, agentId, agentName, vectorFailure, cancellationToken);
        }

        if (_auditStore is not null)
        {
            try
            {
                await _auditStore.RecordAsync(
                    new MemoryAuditEntry(
                        Guid.CreateVersion7(),
                        memory.TenantId,
                        memory.UserId,
                        MemoryAuditAction.Write,
                        Truncate(memory.Content, MemoryAuditEntry.MaxDetailCharacters),
                        memory.CreatedAt)
                    {
                        MemoryId = memory.Id,
                        SessionId = memory.SessionId,
                        RunId = memory.RunId,
                        AgentId = agentId,
                        AgentScope = memory.AgentScope,
                        Category = memory.Category,
                        Tags = memory.Tags,
                        AgentName = agentName,
                        Tiers = savedBackends
                            .Select(backend => ToTier(backend.RequiredCategory))
                            .OfType<MemoryTierKind>()
                            .Distinct()
                            .Order()
                            .ToArray()
                    },
                    cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A memory without an audit entry is invisible to the list, the retention sweep and the erasure, so the save is
                // undone where this attempt created it and fails; a retry audits the memory when a tier still holds it.
                await CompensateUnauditedSaveAsync(memory, createdBackends, ex);
                throw new InvalidOperationException(
                    "The memory was stored but its audit entry could not be recorded; the save was undone and can be retried.", ex);
            }
        }

        await NotifyGraphAsync(memory, agentId, agentName, cancellationToken);
        return memory;
    }

    /// <inheritdoc />
    public async Task<UserMemory?> UpdateAsync(
        string tenantId,
        string userId,
        string memoryId,
        UpdateMemoryCommand command,
        AgentId? agentId = null,
        CancellationToken cancellationToken = default)
    {
        ValidateIdentity(tenantId, userId);
        ArgumentException.ThrowIfNullOrWhiteSpace(memoryId);
        ArgumentNullException.ThrowIfNull(command);
        var tenant = tenantId.Trim();
        var user = userId.Trim();
        var current = await GetAsync(tenant, user, memoryId.Trim(), cancellationToken);
        // Another agent's private memory is not found for this one.
        if (current is null || (agentId is not null && !MemoryVisibility.IsVisible(current.AgentScope, MemoryVisibility.ScopeOf(agentId))))
        {
            return null;
        }

        using var usageScope = ModelCallUsageScope.Begin(new ModelCallAttribution(
            tenant, user, current.SessionId, current.RunId, agentId?.Value.ToString(), "memory"));
        await EnsureEnabledAsync(tenant, agentId, cancellationToken);
        var updated = current with
        {
            Content = NormalizeRequired(command.Content, MaximumContentLength, nameof(command.Content)),
            Category = command.Category is null ? current.Category : NormalizeRequired(command.Category, 64, nameof(command.Category)),
            Reason = command.Reason is null ? current.Reason : NormalizeRequired(command.Reason, 500, nameof(command.Reason)),
            Importance = command.Importance ?? current.Importance,
            Tags = command.Tags is null ? current.Tags : MemoryTags.Normalize(command.Tags),
            UpdatedAt = DateTimeOffset.UtcNow
        };
        EnsureWritable(tenant, user, updated.Content, updated.Reason, updated.Tags);
        if (updated.Importance is < 1 or > 5)
        {
            throw new ArgumentOutOfRangeException(nameof(command.Importance), "Memory importance must be between 1 and 5.");
        }

        return await RewriteAsync(current, updated, agentId, cancellationToken);
    }

    /// <summary>
    /// A save of a fact that is already stored keeps the higher importance and the tags of both, so what the caller added is not lost.
    /// </summary>
    private async Task<UserMemory> MergeDuplicateAsync(
        UserMemory duplicate, int importance, IReadOnlyList<string>? tags, AgentId? agentId, CancellationToken cancellationToken)
    {
        // Only the full record is rewritten: a match built from a search result does not carry the tags it would have to keep.
        var current = await GetAsync(duplicate.TenantId, duplicate.UserId, duplicate.Id, cancellationToken);
        if (current is null)
        {
            return duplicate with { AlreadyExisted = true };
        }

        var mergedTags = (current.Tags ?? []).Concat(tags ?? []).Distinct(StringComparer.OrdinalIgnoreCase).Take(MaximumMergedTags).ToArray();
        if (importance <= current.Importance && mergedTags.Length == (current.Tags?.Count ?? 0))
        {
            return current with { AlreadyExisted = true };
        }

        var updated = current with
        {
            Importance = Math.Max(current.Importance, importance),
            Tags = MemoryTags.Normalize(mergedTags),
            UpdatedAt = DateTimeOffset.UtcNow
        };
        return await RewriteAsync(current, updated, agentId, cancellationToken) with { AlreadyExisted = true };
    }

    private const int MaximumMergedTags = 8;

    private async Task<UserMemory> RewriteAsync(
        UserMemory current, UserMemory updated, AgentId? agentId, CancellationToken cancellationToken)
    {
        var tenant = current.TenantId;
        var user = current.UserId;
        var changedAt = updated.UpdatedAt ?? DateTimeOffset.UtcNow;

        // Every active tier, and any other tier that holds the memory: a tier that is switched off now must not keep the old text.
        IReadOnlySet<MemoryTierKind>? writeTiers = null;
        if (_configResolver is not null)
        {
            var config = await _configResolver.ResolveAsync(tenant, agentId, cancellationToken);
            writeTiers = config.ActiveTiers.Append(MemoryTierKind.FullText).ToHashSet();
        }

        var targets = (await GetActiveBackendsAsync(tenant, writeTiers, cancellationToken))
            .Where(backend => current.AgentScope is null || backend.SupportsAgentScope)
            .ToList();
        foreach (var backend in _backends.Except(targets).ToArray())
        {
            if (current.AgentScope is not null && !backend.SupportsAgentScope)
            {
                continue;
            }

            if (await ExistsAsync(backend, current, cancellationToken) == true)
            {
                targets.Add(backend);
            }
        }

        // A tier that fails leaves the others already rewritten; the call can be repeated, since writing an id again replaces it.
        Exception? vectorFailure = null;
        var written = new List<IMemoryBackend>(targets.Count);
        foreach (var backend in targets)
        {
            try
            {
                await backend.SaveAsync(updated, cancellationToken);
                written.Add(backend);
            }
            catch (Exception ex) when (backend is VectorMemoryBackend && ex is not OperationCanceledException)
            {
                vectorFailure = ex;
            }
        }

        var agentName = agentId is null ? null : await ResolveAgentNameAsync(agentId, tenant, cancellationToken);
        if (targets.Any(backend => backend is VectorMemoryBackend))
        {
            await QueueVectorWritesAsync(updated, agentId, agentName, vectorFailure, cancellationToken);
        }

        if (_auditStore is not null)
        {
            // The entry of the old text is redacted and a new live entry describes the memory as it is now.
            // The new entry keeps the creation date, which is what the retention counts from; the change itself is dated now.
            await _auditStore.MarkDeletedAsync(tenant, updated.Id, changedAt, cancellationToken);
            var entry = new MemoryAuditEntry(
                Guid.CreateVersion7(),
                tenant,
                user,
                MemoryAuditAction.Write,
                Truncate(updated.Content, MemoryAuditEntry.MaxDetailCharacters),
                updated.CreatedAt)
            {
                MemoryId = updated.Id,
                SessionId = updated.SessionId,
                RunId = updated.RunId,
                AgentId = agentId,
                AgentScope = updated.AgentScope,
                Category = updated.Category,
                Tags = updated.Tags,
                AgentName = agentName,
                Tiers = written
                    .Select(backend => ToTier(backend.RequiredCategory))
                    .OfType<MemoryTierKind>()
                    .Distinct()
                    .Order()
                    .ToArray()
            };
            await _auditStore.RecordAsync(entry, cancellationToken);
            await _auditStore.RecordAsync(
                entry with { Id = Guid.CreateVersion7(), Action = MemoryAuditAction.Update, Timestamp = changedAt }, cancellationToken);
        }

        await NotifyGraphAsync(updated, agentId, agentName, cancellationToken);
        return updated;
    }

    /// <summary>
    /// Queues the vector jobs of a save: the write that failed (outbox; a dimension mismatch or a module that is not enabled is a
    /// configuration error that a retry does not fix, so its job is stored as dead with its code), and, while a re-embedding runs, the
    /// write into its target generation. A failure to queue is logged and never fails the save.
    /// </summary>
    private async Task QueueVectorWritesAsync(
        UserMemory memory, AgentId? agentId, string? agentName, Exception? failure, CancellationToken cancellationToken)
    {
        if (failure is not null)
        {
            LariDiagnostics.MemoryTierErrorsCounter.Add(
                1,
                new KeyValuePair<string, object?>("tier", "vector"),
                new KeyValuePair<string, object?>("operation", "write"));
            _logger?.LogWarning(
                failure,
                "The vector write of memory {MemoryId} failed; the memory is saved in the other tiers and the vector write is queued.",
                memory.Id);
        }

        if (_vectorJobQueue is null)
        {
            return;
        }

        try
        {
            var resolution = _embeddingProfiles is null
                ? null
                : await _embeddingProfiles.ResolveAsync(memory.TenantId, forWrite: false, cancellationToken);
            var generation = resolution?.Profile.Generation ?? 0;
            var now = DateTimeOffset.UtcNow;
            MemoryVectorJob Job(int jobGeneration, MemoryVectorJobKind kind, string reason)
                => new(
                    MemoryVectorJob.BuildId(memory.TenantId, memory.Id, jobGeneration),
                    memory.TenantId,
                    memory.UserId,
                    memory.Id,
                    jobGeneration,
                    kind,
                    MemoryVectorJobState.Pending,
                    0,
                    now,
                    now,
                    now)
                {
                    Reason = reason,
                    AgentId = agentId?.Value.ToString(),
                    AgentName = agentName,
                    SessionId = memory.SessionId,
                    RunId = memory.RunId
                };

            if (failure is not null)
            {
                var (reason, deadCode) = ClassifyVectorFailure(failure);
                var job = Job(generation, MemoryVectorJobKind.Write, reason);
                if (deadCode is not null)
                {
                    job = job with { State = MemoryVectorJobState.Dead, Attempts = 1, ErrorCode = deadCode };
                }

                await _vectorJobQueue.EnqueueAsync(job, cancellationToken);
                LariDiagnostics.MemoryVectorOutboxCounter.Add(1, new KeyValuePair<string, object?>("reason", reason));
            }

            if (resolution?.RunTarget is { } target && target.Generation != generation)
            {
                await _vectorJobQueue.EnqueueAsync(Job(target.Generation, MemoryVectorJobKind.Reindex, "reindex"), cancellationToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger?.LogError(ex, "The vector write of memory {MemoryId} could not be queued; the memory is saved without its vector.", memory.Id);
        }
    }

    /// <summary>The queue reason of a failed vector write and, for a configuration error, the code of the dead job.</summary>
    private static (string Reason, string? DeadCode) ClassifyVectorFailure(Exception failure)
        => failure switch
        {
            EmbeddingDimensionMismatchException => ("dimension_mismatch", "dimension_mismatch"),
            ModuleNotEnabledException => ("module_not_enabled", "module_not_enabled"),
            MemoryVectorWriteDeferredException deferred => (deferred.Reason, null),
            SupportingCallBlockedException => (MemoryVectorWriteDeferredException.BudgetBlocked, null),
            _ => (MemoryVectorWriteDeferredException.ProviderError, null)
        };

    /// <summary>The memory graph queues the extraction of the saved memory. A failure is logged and never fails the save.</summary>
    private async Task NotifyGraphAsync(UserMemory memory, AgentId? agentId, string? agentName, CancellationToken cancellationToken)
    {
        if (_graphSaveHook is null)
        {
            return;
        }

        try
        {
            await _graphSaveHook.OnMemorySavedAsync(memory, agentId?.Value.ToString(), agentName, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LariDiagnostics.MemoryGraphEnqueueErrorsCounter.Add(1);
            _logger?.LogWarning(ex, "The memory graph could not queue the extraction of memory {MemoryId}; the memory is saved.", memory.Id);
        }
    }

    private async Task<string?> ResolveAgentNameAsync(AgentId agentId, string tenantId, CancellationToken cancellationToken)
    {
        if (_agentRegistry is null)
        {
            return null;
        }

        try
        {
            return (await _agentRegistry.GetAsync(agentId, tenantId, null, cancellationToken))?.Name;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<UserMemory?> GetAsync(
        string tenantId,
        string userId,
        string memoryId,
        CancellationToken cancellationToken = default)
    {
        ValidateIdentity(tenantId, userId);
        ArgumentException.ThrowIfNullOrWhiteSpace(memoryId);
        foreach (var backend in _backends)
        {
            try
            {
                if (await backend.GetAsync(tenantId.Trim(), userId.Trim(), memoryId.Trim(), cancellationToken) is { } found)
                {
                    return found;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger?.LogWarning(ex, "Memory backend {BackendName} failed to read memory {MemoryId}.", backend.BackendName, memoryId);
            }
        }

        return null;
    }

    /// <summary>Records the write entry of a memory that a backend holds and the audit trail does not know.</summary>
    private async Task EnsureAuditedAsync(UserMemory memory, AgentId? agentId, CancellationToken cancellationToken)
    {
        if (_auditStore is null)
        {
            return;
        }

        var existing = await _auditStore.GetWriteEntryAsync(memory.TenantId, memory.Id, cancellationToken);
        if (existing is not null)
        {
            return;
        }

        await _auditStore.RecordAsync(
            new MemoryAuditEntry(
                Guid.CreateVersion7(),
                memory.TenantId,
                memory.UserId,
                MemoryAuditAction.Write,
                Truncate(memory.Content, MemoryAuditEntry.MaxDetailCharacters),
                memory.CreatedAt)
            {
                MemoryId = memory.Id,
                SessionId = memory.SessionId,
                AgentId = agentId,
                AgentScope = memory.AgentScope,
                Category = memory.Category,
                Tags = memory.Tags,
                Tiers = [MemoryTierKind.FullText]
            },
            cancellationToken);
    }

    /// <summary>Best-effort undo of a save whose audit entry failed: the backends this attempt created and its queued vector writes.</summary>
    private async Task CompensateUnauditedSaveAsync(
        UserMemory memory, IReadOnlyList<IMemoryBackend> createdBackends, Exception auditFailure)
    {
        _logger?.LogWarning(
            auditFailure,
            "The audit entry of memory {MemoryId} could not be recorded; the memory is removed from the backends this attempt wrote.",
            memory.Id);
        if (_vectorJobStore is not null)
        {
            try
            {
                await _vectorJobStore.DeleteForMemoryAsync(memory.TenantId, memory.Id, CancellationToken.None);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger?.LogWarning(ex, "The queued vector writes of memory {MemoryId} could not be removed after an audit failure.", memory.Id);
            }
        }

        foreach (var backend in createdBackends)
        {
            try
            {
                await backend.DeleteAsync(memory.TenantId, memory.UserId, memory.Id, CancellationToken.None);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger?.LogWarning(
                    ex,
                    "Memory {MemoryId} could not be removed from backend {BackendName} after an audit failure; a retry audits it.",
                    memory.Id,
                    backend.BackendName);
            }
        }
    }

    /// <summary>
    /// Looks for a memory of the same user whose content equals the new content after trimming, collapsing whitespace and
    /// ignoring case. Only backends without a required module (the full-text tier, which costs no embedding call) are
    /// asked; a failed lookup means "no duplicate found" so a save is never blocked by it. The match may come from
    /// another session of the same user.
    /// </summary>
    private async Task<UserMemory?> FindDuplicateAsync(
        IReadOnlyList<IMemoryBackend> backends,
        string tenantId,
        string userId,
        string content,
        string? scope,
        CancellationToken cancellationToken)
    {
        var expected = NormalizeForDedupe(content);
        var query = content.Length > DuplicateQueryLength ? content[..DuplicateQueryLength] : content;
        foreach (var backend in backends.Where(backend => backend.RequiredCategory is null))
        {
            try
            {
                if (await backend.FindVisibleByContentAsync(tenantId, userId, content, scope, cancellationToken) is { } exact
                    && MemoryVisibility.IsVisible(exact.AgentScope, scope))
                {
                    return exact;
                }

                var candidates = await backend.SearchVisibleAsync(tenantId, userId, query, null, 5, scope, cancellationToken);
                var match = candidates.FirstOrDefault(candidate => NormalizeForDedupe(candidate.Content) == expected
                    && MemoryVisibility.IsVisible(candidate.AgentScope, scope));
                if (match is not null)
                {
                    return new UserMemory(
                        match.Id,
                        match.Content,
                        tenantId,
                        userId,
                        match.SessionId,
                        string.Empty,
                        match.Category,
                        match.Importance,
                        match.Reason,
                        match.CreatedAt ?? DateTimeOffset.UtcNow)
                    {
                        AgentScope = match.AgentScope
                    };
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger?.LogWarning(
                    ex,
                    "Duplicate lookup failed on backend {BackendName}; the memory is saved without it.",
                    backend.BackendName);
            }
        }

        return null;
    }

    // Striped, so the number of locks stays fixed. Two different facts that share a stripe only wait for each other.
    private static readonly SemaphoreSlim[] ContentLocks =
        Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private static async Task<IDisposable> LockContentAsync(
        string tenantId, string userId, string content, CancellationToken cancellationToken)
    {
        var stripe = (uint)HashCode.Combine(tenantId, userId, NormalizeForDedupe(content)) % (uint)ContentLocks.Length;
        var gate = ContentLocks[stripe];
        await gate.WaitAsync(cancellationToken);
        return new Releaser(gate);
    }

    private sealed class Releaser(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }

    private static string NormalizeForDedupe(string value) => MemoryContentKey.Normalize(value);

    private const int DuplicateQueryLength = 1000;

    /// <summary>A failed probe counts as "cannot tell", which keeps the memory in that backend.</summary>
    private static async Task<bool?> ExistsAsync(IMemoryBackend backend, UserMemory memory, CancellationToken cancellationToken)
    {
        try
        {
            return await backend.ExistsAsync(memory.TenantId, memory.UserId, memory.Id, cancellationToken);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private static string CreateMemoryId(string tenantId, string userId, string? idempotencyKey)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            return Guid.CreateVersion7().ToString();
        }

        // Tenant and user are part of the hash: stores that upsert by id alone must not let two users collide.
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{tenantId.Trim()}\n{userId.Trim()}\n{idempotencyKey.Trim()}"));
        return new Guid(hash.AsSpan(0, 16)).ToString();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MemorySearchResult>> SearchAsync(
        string tenantId,
        string userId,
        string query,
        string? sessionId = null,
        int limit = 5,
        AgentId? agentId = null,
        CancellationToken cancellationToken = default)
    {
        ValidateIdentity(tenantId, userId);
        // Reranking and graph entity extraction inside the search are billed to this user, session and agent.
        using var usageScope = ModelCallUsageScope.Begin(new ModelCallAttribution(
            tenantId, userId, sessionId, AgentId: agentId?.Value.ToString(), ModuleName: "memory"));
        await EnsureEnabledAsync(tenantId, agentId, cancellationToken);
        var normalizedQuery = NormalizeRequired(query, MaximumQueryLength, nameof(query));
        var clampedLimit = Math.Clamp(limit, 1, MemoryRetrievalLimits.MaxFinalTopK);

        MemoryConfig? resolvedConfig = null;
        if (_configResolver is not null)
        {
            using var configStage = LariDiagnostics.BeginMemoryRecallStage("config");
            resolvedConfig = await _configResolver.ResolveAsync(tenantId, agentId, cancellationToken);
        }

        var rankingPolicy = resolvedConfig is null
            ? await ResolveRankingPolicyAsync(tenantId, agentId, cancellationToken)
            : resolvedConfig.ToRankingPolicy(tenantId, agentId);
        // A policy stored before the limits were lowered may hold a larger value: it is clamped on read.
        var perBackendLimit = Math.Clamp(rankingPolicy.TopKPerBackend, 1, MemoryRetrievalLimits.MaxTopKPerBackend);
        var finalTopK = Math.Clamp(rankingPolicy.FinalTopK, 1, MemoryRetrievalLimits.MaxFinalTopK);

        var backends = await GetActiveBackendsAsync(
            tenantId,
            resolvedConfig?.ActiveTiers.ToHashSet(),
            cancellationToken);

        var reader = MemoryVisibility.ScopeOf(agentId);

        // backends used to be queried sequentially
        // (foreach + await), so total latency scaled linearly with the number of
        // active backends instead of with the slowest one. Run them concurrently
        // and fan the results back in by backend name.
        var stage = LariDiagnostics.BeginMemoryRecallStage("tiers");
        var searchTasks = backends
            .Select(backend => SearchBackendSafelyAsync(
                backend, tenantId, userId, normalizedQuery, sessionId, perBackendLimit, reader, cancellationToken))
            .ToArray();
        var searchResults = await Task.WhenAll(searchTasks);
        stage.Dispose();
        // Before any ranker or reranker sees them.
        await RemoveUnreadableCitationsAsync(searchResults, tenantId.Trim(), agentId, cancellationToken);

        var backendResults = new Dictionary<string, IReadOnlyList<MemorySearchResult>>(backends.Count);
        for (var i = 0; i < backends.Count; i++)
        {
            backendResults[backends[i].BackendName] = searchResults[i];
        }

        // MinScore is a floor on the retrieval score a tier gave the memory (its best tier score), applied before the ranking: the
        // fused and the reranked scores are not on that scale (rank fusion scores are small, a reranker only orders), and a recency or
        // importance boost must not bring back a memory the search found irrelevant.
        var candidates = rankingPolicy.MinScore is { } minScore
            ? backendResults.ToDictionary(
                pair => pair.Key,
                pair => (IReadOnlyList<MemorySearchResult>)pair.Value.Where(result => result.Score >= minScore).ToArray())
            : backendResults;

        // The rankers cut to FinalTopK: the cut is made last, after the graph recall and the rerank, so both work on the whole pool.
        var poolSize = Math.Max(1, candidates.Values.Sum(results => results.Count));
        var poolPolicy = rankingPolicy with { FinalTopK = poolSize };
        var (ranker, degradedFrom) = SelectRanker(rankingPolicy.Strategy);
        stage = LariDiagnostics.BeginMemoryRecallStage("rank");
        var ranked = ranker is IQueryAwareMemoryResultRanker queryAwareRanker
            ? await queryAwareRanker.RankAsync(candidates, poolPolicy, normalizedQuery, cancellationToken)
            : ranker.Rank(candidates, poolPolicy);

        stage.Dispose();

        // A ranker (the remote memory worker among them) only orders what the tiers returned for this reader: anything else is dropped.
        var allowed = candidates.Values.SelectMany(results => results).Select(result => result.Id).ToHashSet(StringComparer.Ordinal);
        ranked = ranked.Where(result => allowed.Contains(result.Id) && MemoryVisibility.IsVisible(result.AgentScope, reader)).ToArray();

        // The score the ranking strategy gave each memory, kept for the audit before the graph recall and the rerank change it.
        var fusedScores = new Dictionary<string, double>(ranked.Count, StringComparer.Ordinal);
        foreach (var item in ranked)
        {
            fusedScores.TryAdd(item.Id, item.Score);
        }

        var effectiveStrategy = ranker.Strategy;
        var graphBoosted = ranker.Strategy == MemoryRankingStrategyKind.GraphBoosted;
        if (graphBoosted && _graphRecall is not { Enabled: true })
        {
            // The boost has nothing to read: the memory graph recall is off on this host. The ranking is the plain score merge, visibly.
            effectiveStrategy = MemoryRankingStrategyKind.ScoreMerge;
            RecordDegradation(MemoryRankingStrategyKind.GraphBoosted, effectiveStrategy, "graph_recall_disabled");
        }
        else if (degradedFrom is { } requested)
        {
            RecordDegradation(requested, ranker.Strategy, "ranker_not_registered");
        }

        if (_graphRecall is { Enabled: true })
        {
            using var graphStage = LariDiagnostics.BeginMemoryRecallStage("graph");
            ranked = await ApplyGraphRecallAsync(ranked, backends, tenantId.Trim(), userId.Trim(), normalizedQuery, sessionId, reader, cancellationToken);
        }

        if (effectiveStrategy != MemoryRankingStrategyKind.RecencyImportance && rankingPolicy.ImportanceWeight > 0)
        {
            // Order only: the scores stay what the tiers and the fusion gave, so the score floors keep their meaning.
            ranked = ranked
                .OrderByDescending(item => item.Score
                    * (1 + (rankingPolicy.ImportanceWeight * RecencyImportanceRanker.NormalizeImportance(item.Importance))))
                .ToArray();
        }

        if (rankingPolicy.EnableCrossEncoderRerank)
        {
            using var rerankStage = LariDiagnostics.BeginMemoryRecallStage("rerank");
            ranked = await RerankAsync(ranked, rankingPolicy, tenantId, normalizedQuery, finalTopK, cancellationToken);
        }

        var finalLimit = Math.Min(Math.Min(clampedLimit, finalTopK), ranked.Count);
        var merged = ranked.Take(finalLimit).ToArray();
        RecordSearchOutcome(effectiveStrategy, merged.Length);

        if (_auditStore is not null && _searchAudit.Mode != MemorySearchAuditMode.Off)
        {
            // The three scores all describe the first returned memory: what each tier scored it, what the fusion scored it, and
            // what it has after the graph recall and the rerank (the score the caller sees).
            var perBackendScores = new Dictionary<string, double>();
            double? fusedScore = null;
            if (merged.Length > 0)
            {
                var first = merged[0];
                foreach (var (backendName, results) in backendResults)
                {
                    var match = results.FirstOrDefault(r => r.Id == first.Id);
                    if (match is not null)
                    {
                        perBackendScores[backendName] = match.Score;
                    }
                }

                fusedScore = fusedScores.TryGetValue(first.Id, out var fused) ? fused : null;
            }

            var entry = new MemoryAuditEntry(
                Guid.CreateVersion7(),
                tenantId.Trim(),
                userId.Trim(),
                MemoryAuditAction.Search,
                // Only a hash and the length of the query: the query is often the user's whole message.
                MemoryAuditEntry.DescribeSearchQuery(normalizedQuery),
                DateTimeOffset.UtcNow)
            {
                SessionId = sessionId,
                ResolvedStrategy = effectiveStrategy.ToString(),
                PerBackendScores = perBackendScores.Count > 0 ? perBackendScores : null,
                FusedScore = fusedScore,
                FinalScore = merged.Length > 0 ? merged[0].Score : null,
                ReturnedCount = merged.Length
            };
            if (_searchAuditQueue?.TryEnqueue(entry) != true)
            {
                try
                {
                    await _auditStore.RecordAsync(entry, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    _logger?.LogWarning(ex, "Memory search audit entry could not be recorded; returning the results.");
                }
            }
        }

        return merged;
    }

    /// <summary>
    /// The graph recall (only when <c>Memory:Graph:Recall:Enabled</c> is on; with the switch off this method is never reached): a result
    /// that the user's entity graph links to the entities the query names gets a bounded boost, and up to
    /// <see cref="IMemoryGraphRecall.MaxAdded"/> memories the search did not return, found through the graph, are added after the results
    /// with a score below the boost. It never removes a result, and a graph failure leaves the ranked list as it was.
    /// </summary>
    private async Task<IReadOnlyList<MemorySearchResult>> ApplyGraphRecallAsync(
        IReadOnlyList<MemorySearchResult> ranked,
        IReadOnlyList<IMemoryBackend> backends,
        string tenantId,
        string userId,
        string query,
        string? sessionId,
        string? reader,
        CancellationToken cancellationToken)
    {
        try
        {
            var recall = _graphRecall!;
            var hits = await recall.FindAsync(tenantId, userId, query, 20, cancellationToken);
            if (hits.Count == 0)
            {
                return ranked;
            }

            var byId = hits.ToDictionary(hit => hit.MemoryId, StringComparer.Ordinal);
            var result = ranked
                .Select(item => byId.TryGetValue(item.Id, out var hit) ? item with { Score = item.Score + recall.Boost * hit.Score } : item)
                .ToList();
            var present = result.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
            var added = 0;
            foreach (var hit in hits.OrderByDescending(hit => hit.Score))
            {
                if (added >= recall.MaxAdded)
                {
                    break;
                }

                if (present.Contains(hit.MemoryId))
                {
                    continue;
                }

                var memory = await ReadMemoryAsync(backends, tenantId, userId, hit.MemoryId, cancellationToken);
                if (memory is null || !MemoryVisibility.IsVisible(memory.AgentScope, reader)
                    || (!string.IsNullOrWhiteSpace(sessionId) && memory.SessionId != sessionId))
                {
                    continue;
                }

                result.Add(new MemorySearchResult(
                    memory.Id, memory.Content, recall.Boost * hit.Score * 0.5, memory.SessionId, memory.Category,
                    memory.Importance, memory.Reason, memory.CreatedAt)
                {
                    AgentScope = memory.AgentScope
                });
                present.Add(memory.Id);
                added++;
            }

            return result.OrderByDescending(item => item.Score).ToArray();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger?.LogWarning(ex, "The memory graph recall failed; the search keeps its own ranking.");
            return ranked;
        }
    }

    private static async Task<UserMemory?> ReadMemoryAsync(
        IReadOnlyList<IMemoryBackend> backends, string tenantId, string userId, string memoryId, CancellationToken cancellationToken)
    {
        foreach (var backend in backends)
        {
            if (await backend.GetAsync(tenantId, userId, memoryId, cancellationToken) is { } memory)
            {
                return memory;
            }
        }

        return null;
    }

    private async Task<IReadOnlyList<MemorySearchResult>> SearchBackendSafelyAsync(
        IMemoryBackend backend,
        string tenantId,
        string userId,
        string query,
        string? sessionId,
        int limit,
        string? reader,
        CancellationToken cancellationToken)
    {
        try
        {
            var found = await backend.SearchVisibleAsync(tenantId, userId, query, sessionId, limit, reader, cancellationToken);
            return found.Where(result => MemoryVisibility.IsVisible(result.AgentScope, reader)).ToArray();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LariDiagnostics.MemoryTierErrorsCounter.Add(
                1,
                new KeyValuePair<string, object?>("tier", TierLabel(backend)),
                new KeyValuePair<string, object?>("operation", "search"));
            _logger?.LogWarning(
                ex,
                "Memory backend {BackendName} failed during search; continuing without it.",
                backend.BackendName);
            return [];
        }
    }

    /// <summary>
    /// Keeps only the cited chunks of collections the reading agent may use. Without an agent, a way to tell or a collection on
    /// the chunk, the chunk is left out.
    /// </summary>
    private async Task RemoveUnreadableCitationsAsync(
        IReadOnlyList<MemorySearchResult>[] tiers, string tenantId, AgentId? agentId, CancellationToken cancellationToken)
    {
        if (!tiers.Any(tier => tier.Any(result => result.ReferencedChunks is { Count: > 0 })))
        {
            return;
        }

        var readable = new HashSet<Guid>();
        try
        {
            if (agentId is { } reader && _agentRegistry is not null && _knowledgeBases is not null
                && await _agentRegistry.GetAsync(reader, tenantId, null, cancellationToken) is { } agent)
            {
                var cited = tiers.SelectMany(tier => tier)
                    .SelectMany(result => result.ReferencedChunks ?? [])
                    .Select(chunk => chunk.CollectionId)
                    .OfType<Guid>()
                    .Distinct();
                foreach (var collectionId in cited)
                {
                    if (await _knowledgeBases.CanAccessCollectionAsync(agent, collectionId, tenantId, cancellationToken))
                    {
                        readable.Add(collectionId);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger?.LogWarning(ex, "The agent's collections could not be checked; the search returns no cited passages it has not confirmed.");
        }

        for (var i = 0; i < tiers.Length; i++)
        {
            tiers[i] = tiers[i]
                .Select(result => result.ReferencedChunks is { Count: > 0 } chunks
                    ? result with { ReferencedChunks = chunks.Where(chunk => chunk.CollectionId is { } id && readable.Contains(id)).ToArray() }
                    : result)
                .ToArray();
        }
    }

    private async Task<MemoryRankingPolicy> ResolveRankingPolicyAsync(
        string tenantId, AgentId? agentId, CancellationToken cancellationToken)
    {
        if (_rankingPolicyStore is not null)
        {
            return await _rankingPolicyStore.GetAsync(tenantId, agentId, cancellationToken);
        }

        return MemoryRankingPolicy.CreateDefault(tenantId);
    }

    private (IMemoryResultRanker Ranker, MemoryRankingStrategyKind? DegradedFrom) SelectRanker(MemoryRankingStrategyKind requested)
    {
        if (_rankers.Count == 0)
        {
            return (new ScoreMergeRanker(), requested == MemoryRankingStrategyKind.ScoreMerge ? null : requested);
        }

        // degradation used to be silent — a DI
        // misconfiguration (e.g. forgetting to register a ranker) changed
        // ranking behavior with no signal an operator could act on.
        var (ranker, degradedFrom) = MemoryRankingStrategyDegradation.ResolveWithDiagnostics(requested, _rankers);
        if (degradedFrom is not null)
        {
            _logger?.LogWarning(
                "Memory ranking strategy {RequestedStrategy} is not registered; degraded to {ResolvedStrategy}. " +
                "Check that the corresponding IMemoryResultRanker is wired in dependency injection.",
                degradedFrom,
                ranker.Strategy);
        }

        return (ranker, degradedFrom);
    }

    private void RecordDegradation(MemoryRankingStrategyKind requested, MemoryRankingStrategyKind resolved, string reason)
    {
        LariDiagnostics.MemoryRankingDegradedCounter.Add(
            1,
            new KeyValuePair<string, object?>("requested", requested.ToString()),
            new KeyValuePair<string, object?>("resolved", resolved.ToString()),
            new KeyValuePair<string, object?>("reason", reason));
        if (reason == "graph_recall_disabled")
        {
            _logger?.LogWarning(
                "The GraphBoosted memory strategy needs the memory graph recall (Memory:Graph:Recall:Enabled), which is off: the search ran {ResolvedStrategy}.",
                resolved);
        }
    }

    private static void RecordSearchOutcome(MemoryRankingStrategyKind strategy, int returned)
    {
        LariDiagnostics.MemoryRankingStrategyCounter.Add(1, new KeyValuePair<string, object?>("strategy", strategy.ToString()));
        LariDiagnostics.MemorySearchResultsHistogram.Record(returned);
        if (returned == 0)
        {
            LariDiagnostics.MemoryEmptySearchesCounter.Add(1);
        }
    }

    /// <summary>
    /// Reorders the best candidates of the pool with the tenant's reranker. Only the order changes (every memory keeps its retrieval
    /// score); a reranker that fails, is unavailable or is blocked by a used-up budget leaves the ranked order as it was.
    /// </summary>
    private async Task<IReadOnlyList<MemorySearchResult>> RerankAsync(
        IReadOnlyList<MemorySearchResult> ranked,
        MemoryRankingPolicy policy,
        string tenantId,
        string query,
        int finalTopK,
        CancellationToken cancellationToken)
    {
        if (ranked.Count < 2)
        {
            RecordRerank("skipped");
            return ranked;
        }

        try
        {
            var adapter = _rerankerProvider is not null
                ? await _rerankerProvider.ResolveAsync(tenantId, policy.RerankModelId, cancellationToken)
                : _reranker;
            if (adapter is null)
            {
                RecordRerank("unavailable");
                return ranked;
            }

            // The reranker sees at least what the search returns: a window smaller than the cut would rerank less than it shows.
            var window = Math.Clamp(
                Math.Max(policy.RerankCandidates ?? MemoryRetrievalLimits.DefaultRerankCandidates, finalTopK),
                1,
                MemoryRetrievalLimits.MaxRerankCandidates);
            var head = ranked.Take(window).ToArray();
            var outcome = await adapter.RerankWithOutcomeAsync(head, query, cancellationToken);
            if (!outcome.Applied)
            {
                RecordRerank("blocked");
                return ranked;
            }

            RecordRerank("applied");
            var combined = new List<MemorySearchResult>(outcome.Results);
            for (var i = window; i < ranked.Count; i++)
            {
                combined.Add(ranked[i]);
            }

            return combined;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            RecordRerank("failed");
            _logger?.LogWarning(ex, "Memory reranker failed during search; keeping the ranked order.");
            return ranked;
        }
    }

    private static void RecordRerank(string outcome)
        => LariDiagnostics.MemoryRerankCounter.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    /// <summary>
    /// Erases the memory from every tier first (the queued vector writes, the full-text, vector (the current and the target generation of
    /// a re-embedding) and graph tiers, the memory graph) and only then marks the audit entry deleted. A failing tier does not stop the
    /// others; when any tier did not confirm, the audit entry stays live and a <see cref="MemoryEraseIncompleteException"/> names the
    /// failed tiers. A retry is idempotent: a tier that no longer holds the memory confirms.
    /// </summary>
    /// <inheritdoc />
    public async Task<bool> DeleteAsync(
        string tenantId,
        string userId,
        string memoryId,
        CancellationToken cancellationToken = default)
    {
        ValidateIdentity(tenantId, userId);
        ArgumentException.ThrowIfNullOrWhiteSpace(memoryId);

        // The audit entry names the owner of the memory: an id that another user wrote is not found for this user, and nothing of it
        // (queued vector writes, audit entry) is touched.
        if (_auditStore is not null)
        {
            var written = await _auditStore.GetWriteEntryAsync(tenantId.Trim(), memoryId.Trim(), cancellationToken);
            if (written is not null && !string.Equals(written.UserId, userId.Trim(), StringComparison.Ordinal))
            {
                return false;
            }
        }

        // Deletion ignores module enablement: a memory saved while a tier was enabled must not survive
        // in that tier's store after the tenant disables the module.
        var anyDeleted = false;
        var failedTiers = new SortedSet<string>(StringComparer.Ordinal);
        Exception? firstFailure = null;

        // The queued vector writes of the memory go first, so a retry cannot write the vector again after the points are removed.
        if (_vectorJobStore is not null)
        {
            try
            {
                await _vectorJobStore.DeleteForMemoryAsync(tenantId.Trim(), memoryId.Trim(), cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failedTiers.Add(VectorJobsTier);
                firstFailure ??= ex;
                RecordTierError("vector");
                _logger?.LogWarning(ex, "Failed to delete the queued vector writes of memory {MemoryId}.", memoryId);
            }
        }

        foreach (var backend in _backends)
        {
            try
            {
                var deleted = await backend.DeleteAsync(tenantId, userId, memoryId, cancellationToken);
                anyDeleted = anyDeleted || deleted;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failedTiers.Add(backend.BackendName);
                firstFailure ??= ex;
                RecordTierError(TierLabel(backend));
                _logger?.LogWarning(
                    ex,
                    "Failed to delete memory {MemoryId} on backend {BackendName}.",
                    memoryId,
                    backend.BackendName);
            }
        }

        if (_graphErasure is not null)
        {
            try
            {
                await _graphErasure.DeleteMemoryAsync(tenantId.Trim(), userId.Trim(), memoryId.Trim(), cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failedTiers.Add(GraphTier);
                firstFailure ??= ex;
                RecordTierError(GraphTier);
                _logger?.LogWarning(ex, "The memory graph data of memory {MemoryId} could not be removed.", memoryId);
            }
        }

        if (failedTiers.Count > 0)
        {
            // The audit entry stays live, so the memory is still listed and the erasure can be retried.
            throw new MemoryEraseIncompleteException(failedTiers, 1, firstFailure);
        }

        if (_auditStore is not null)
        {
            var deletedAt = DateTimeOffset.UtcNow;
            await _auditStore.MarkDeletedAsync(tenantId.Trim(), memoryId, deletedAt, cancellationToken);
            await _auditStore.RecordAsync(
                new MemoryAuditEntry(
                    Guid.CreateVersion7(),
                    tenantId.Trim(),
                    userId.Trim(),
                    MemoryAuditAction.Delete,
                    "Memory deleted.",
                    deletedAt)
                {
                    MemoryId = memoryId
                },
                cancellationToken);
        }

        return anyDeleted;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MemoryAuditEntry>> ListByUserAsync(
        string tenantId,
        string userId,
        int limit = 200,
        CancellationToken cancellationToken = default)
    {
        ValidateIdentity(tenantId, userId);
        var auditStore = RequireAuditStore();
        var wanted = Math.Clamp(limit, 1, 1_000);
        var tenant = tenantId.Trim();
        var user = userId.Trim();

        // The live writes are read by keyset pages of the audit store, never from a window of the newest entries of any action: the
        // search entries of the automatic recall must not push the memories out of the list.
        var found = new List<MemoryAuditEntry>(Math.Min(wanted, MemoryMapQuery.MaximumLimit));
        MemoryMapCursor? cursor = null;
        do
        {
            var page = await auditStore.QueryLiveWritesAsync(
                tenant,
                new MemoryMapQuery(user, Limit: Math.Min(MemoryMapQuery.MaximumLimit, wanted - found.Count), After: cursor),
                cancellationToken);
            foreach (var entry in page.Items)
            {
                if (IsLiveWrite(entry) && string.Equals(entry.UserId, user, StringComparison.Ordinal))
                {
                    found.Add(entry);
                    if (found.Count >= wanted)
                    {
                        break;
                    }
                }
            }

            cursor = page.Next;
        }
        while (cursor is not null && found.Count < wanted);

        return found;
    }

    /// <inheritdoc />
    public async Task<int> DeleteAllForUserAsync(
        string tenantId,
        string userId,
        CancellationToken cancellationToken = default)
    {
        ValidateIdentity(tenantId, userId);
        var auditStore = RequireAuditStore();
        var attempted = new HashSet<string>(StringComparer.Ordinal);
        var failedTiers = new SortedSet<string>(StringComparer.Ordinal);
        var failedMemories = 0;
        var deleted = 0;
        while (true)
        {
            // Queued vector writes of the user go first (also those of memories the audit does not list). Every memory is attempted in
            // every tier even when one fails: the memories that did not erase completely stay live and are named by tier at the end.
            if (!await TryDeleteVectorJobsOfUserAsync(tenantId.Trim(), userId.Trim(), cancellationToken))
            {
                failedTiers.Add(VectorJobsTier);
            }

            // The live writes of the user are read by keyset pages of the audit store, never from a window of the newest entries of any
            // action: a user with many recent searches or more than a window of memories is erased completely. A pass that finds no
            // live memory not attempted yet ends the erasure.
            var page = await CollectUnattemptedLiveWritesAsync(auditStore, tenantId.Trim(), userId.Trim(), attempted, cancellationToken);
            if (page.Length == 0)
            {
                // After the per-memory loop, every backend removes what it still holds for the user: a memory the audit trail does not
                // list (its audit write failed, or it was inserted directly) does not survive the erasure.
                foreach (var backend in _backends)
                {
                    try
                    {
                        await backend.DeleteAllForUserAsync(tenantId.Trim(), userId.Trim(), cancellationToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        failedTiers.Add(backend.BackendName);
                        RecordTierError(TierLabel(backend));
                        _logger?.LogWarning(ex, "Backend {BackendName} could not erase the memories of a user by owner.", backend.BackendName);
                    }
                }

                if (_graphErasure is not null)
                {
                    try
                    {
                        await _graphErasure.DeleteUserAsync(tenantId.Trim(), userId.Trim(), cancellationToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        failedTiers.Add(GraphTier);
                        RecordTierError(GraphTier);
                        _logger?.LogWarning(ex, "The memory graph of a user could not be removed.");
                    }
                }

                if (failedTiers.Count > 0)
                {
                    // Nothing is redacted and the failed memories stay live: a retry redoes the whole erasure.
                    throw new MemoryEraseIncompleteException(failedTiers, Math.Max(failedMemories, 1));
                }

                // The search excerpts of the user (their queries) are personal data too: they are redacted once every memory is
                // gone, also when the user had none. Entries still queued are written first so they are redacted as well.
                if (_searchAuditQueue is not null)
                {
                    await _searchAuditQueue.FlushAsync(cancellationToken);
                }

                await auditStore.RedactSearchDetailsAsync(
                    tenantId.Trim(), userId.Trim(), olderThan: null, DateTimeOffset.UtcNow, cancellationToken);
                return deleted;
            }

            foreach (var entry in page)
            {
                try
                {
                    await DeleteAsync(tenantId, userId, entry.MemoryId!, cancellationToken);
                    deleted++;
                }
                catch (MemoryEraseIncompleteException ex)
                {
                    failedMemories++;
                    failedTiers.UnionWith(ex.FailedTiers);
                }
            }
        }
    }

    private static async Task<MemoryAuditEntry[]> CollectUnattemptedLiveWritesAsync(
        IMemoryAuditStore auditStore,
        string tenantId,
        string userId,
        HashSet<string> attempted,
        CancellationToken cancellationToken)
    {
        var found = new List<MemoryAuditEntry>();
        MemoryMapCursor? cursor = null;
        do
        {
            var result = await auditStore.QueryLiveWritesAsync(
                tenantId, new MemoryMapQuery(userId, Limit: MemoryMapQuery.MaximumLimit, After: cursor), cancellationToken);
            foreach (var entry in result.Items)
            {
                if (IsLiveWrite(entry) && string.Equals(entry.UserId, userId, StringComparison.Ordinal) && attempted.Add(entry.MemoryId!))
                {
                    found.Add(entry);
                }
            }

            cursor = result.Next;
        }
        while (cursor is not null);

        return found.ToArray();
    }

    private const string VectorJobsTier = "vector-jobs";
    private const string GraphTier = "memory-graph";

    private static void RecordTierError(string tier)
        => LariDiagnostics.MemoryTierErrorsCounter.Add(
            1,
            new KeyValuePair<string, object?>("tier", tier),
            new KeyValuePair<string, object?>("operation", "delete"));

    private async Task<bool> TryDeleteVectorJobsOfUserAsync(string tenantId, string userId, CancellationToken cancellationToken)
    {
        if (_vectorJobStore is null)
        {
            return true;
        }

        try
        {
            await _vectorJobStore.DeleteForUserAsync(tenantId, userId, cancellationToken);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            RecordTierError("vector");
            _logger?.LogWarning(ex, "Failed to delete the queued vector writes of a user.");
            return false;
        }
    }

    private static bool IsLiveWrite(MemoryAuditEntry entry)
        => entry.Action == MemoryAuditAction.Write
            && entry.DeletedAt is null
            && !string.IsNullOrWhiteSpace(entry.MemoryId);

    private IMemoryAuditStore RequireAuditStore()
        => _auditStore ?? throw new InvalidOperationException(
            "Listing or erasing the memories of a user requires a memory audit store.");

    private static string TierLabel(IMemoryBackend backend)
        => ToTier(backend.RequiredCategory) is { } tier ? MemoryConfigValidation.TierKey(tier) : "other";

    private static MemoryTierKind? ToTier(ModuleCategory? category)
        => category switch
        {
            null => MemoryTierKind.FullText,
            ModuleCategory.VectorStorage => MemoryTierKind.Vector,
            ModuleCategory.GraphStorage => MemoryTierKind.Graph,
            _ => null
        };

    private static string Truncate(string value, int maximumLength)
        => value.Length <= maximumLength ? value : value[..maximumLength];

    private static void ValidateIdentity(string tenantId, string userId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
    }

    private static string NormalizeRequired(string value, int maximumLength, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameterName);
        var normalized = value.Trim();
        if (normalized.Length > maximumLength)
        {
            throw new ArgumentException(
                $"{parameterName} cannot exceed {maximumLength} characters.", parameterName);
        }

        return normalized;
    }
}

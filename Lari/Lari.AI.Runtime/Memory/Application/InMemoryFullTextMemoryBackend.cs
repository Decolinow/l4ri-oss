using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Modules.Domain;
using System.Collections.Concurrent;

namespace Lari.AI.Runtime.Memory.Application;

/// <summary>
/// Core memory tier: keyword-match search over an in-process dictionary.
/// Always active (<see cref="RequiredCategory"/> is <see langword="null"/>)
/// — this is what makes memory work with zero optional modules enabled,
/// mirroring the in-memory hosting mode used for every other store in this
/// codebase when no durable backend is configured. The Mongo-backed
/// equivalent (<c>MongoFullTextMemoryBackend</c>, in
/// <c>Lari.AI.Persistence.MongoDB</c>) replaces this one when
/// <c>useMongo</c> is true.
/// </summary>
public sealed class InMemoryFullTextMemoryBackend : IMemoryBackend
{
    private readonly ConcurrentDictionary<string, UserMemory> _memories = new();
    private readonly MemoryTextAnalyzer _analyzer;

    /// <param name="options">The language of the tier (<c>Memory:FullText:Language</c>); null is <c>simple</c>: words are matched as written.</param>
    public InMemoryFullTextMemoryBackend(MemoryFullTextOptions? options = null)
        => _analyzer = new MemoryTextAnalyzer(options?.ParsedLanguage ?? MemoryFullTextLanguage.Simple);

    /// <inheritdoc />
    public string BackendName => "fulltext";
    /// <inheritdoc />
    public ModuleCategory? RequiredCategory => null;

    /// <inheritdoc />
    public bool SupportsAgentScope => true;

    /// <inheritdoc />
    public Task SaveAsync(UserMemory memory, CancellationToken cancellationToken = default)
    {
        // Only the owning tenant and user may replace a memory; a foreign id is refused.
        _memories.AddOrUpdate(
            memory.Id,
            memory,
            (_, existing) => existing.TenantId.Equals(memory.TenantId, StringComparison.Ordinal)
                && existing.UserId.Equals(memory.UserId, StringComparison.Ordinal)
                    ? memory
                    : throw new UnauthorizedAccessException("The memory belongs to another owner and cannot be overwritten."));
        return Task.CompletedTask;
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
    public Task<IReadOnlyList<MemorySearchResult>> SearchVisibleAsync(
        string tenantId,
        string userId,
        string query,
        string? sessionId,
        int limit,
        string? agentScope,
        CancellationToken cancellationToken = default)
    {
        var terms = _analyzer.Terms(query);

        IReadOnlyList<MemorySearchResult> matches = _memories.Values
            .Where(memory =>
                // Identity is exact (ordinal), matching the vector tier's per-user
                // collection key: "Alice" and "alice" are different users.
                memory.TenantId.Equals(tenantId, StringComparison.Ordinal)
                && memory.UserId.Equals(userId, StringComparison.Ordinal)
                && MemoryVisibility.IsVisible(memory.AgentScope, agentScope)
                && (string.IsNullOrWhiteSpace(sessionId) || memory.SessionId == sessionId))
            .Select(memory => (Memory: memory, Score: ScoreMatch(memory.Content, terms)))
            .Where(candidate => candidate.Score > 0)
            .OrderByDescending(candidate => candidate.Score)
            .ThenByDescending(candidate => candidate.Memory.CreatedAt)
            .Take(Math.Clamp(limit, 1, MemoryRetrievalLimits.MaxTopKPerBackend))
            .Select(candidate => new MemorySearchResult(
                candidate.Memory.Id,
                candidate.Memory.Content,
                candidate.Score,
                candidate.Memory.SessionId,
                candidate.Memory.Category,
                candidate.Memory.Importance,
                candidate.Memory.Reason,
                candidate.Memory.CreatedAt,
                null)
            {
                AgentScope = candidate.Memory.AgentScope
            })
            .ToArray();

        return Task.FromResult(matches);
    }

    /// <inheritdoc />
    public Task<bool> DeleteAsync(
        string tenantId,
        string userId,
        string memoryId,
        CancellationToken cancellationToken = default)
    {
        // Only the owning tenant and user may delete a memory; a foreign id is reported as not found.
        if (!_memories.TryGetValue(memoryId, out var memory)
            || !memory.TenantId.Equals(tenantId, StringComparison.Ordinal)
            || !memory.UserId.Equals(userId, StringComparison.Ordinal))
        {
            return Task.FromResult(false);
        }

        return Task.FromResult(_memories.TryRemove(new KeyValuePair<string, UserMemory>(memoryId, memory)));
    }

    /// <inheritdoc />
    public Task<int> DeleteAllForUserAsync(
        string tenantId,
        string userId,
        CancellationToken cancellationToken = default)
    {
        var removed = 0;
        foreach (var memory in _memories.Values)
        {
            if (memory.TenantId.Equals(tenantId, StringComparison.Ordinal)
                && memory.UserId.Equals(userId, StringComparison.Ordinal)
                && _memories.TryRemove(new KeyValuePair<string, UserMemory>(memory.Id, memory)))
            {
                removed++;
            }
        }

        return Task.FromResult(removed);
    }

    /// <inheritdoc />
    public Task<UserMemory?> GetAsync(
        string tenantId,
        string userId,
        string memoryId,
        CancellationToken cancellationToken = default)
        => Task.FromResult(
            _memories.TryGetValue(memoryId, out var memory)
            && memory.TenantId.Equals(tenantId, StringComparison.Ordinal)
            && memory.UserId.Equals(userId, StringComparison.Ordinal)
                ? memory
                : null);

    /// <inheritdoc />
    public Task<UserMemory?> FindByContentAsync(
        string tenantId,
        string userId,
        string content,
        CancellationToken cancellationToken = default)
        => FindVisibleByContentAsync(tenantId, userId, content, agentScope: null, cancellationToken);

    /// <inheritdoc />
    public Task<UserMemory?> FindVisibleByContentAsync(
        string tenantId,
        string userId,
        string content,
        string? agentScope,
        CancellationToken cancellationToken = default)
    {
        var wanted = Words(content);
        return Task.FromResult(_memories.Values
            .Where(memory => memory.TenantId.Equals(tenantId, StringComparison.Ordinal)
                && memory.UserId.Equals(userId, StringComparison.Ordinal)
                && MemoryVisibility.IsVisible(memory.AgentScope, agentScope)
                && Words(memory.Content).SequenceEqual(wanted, StringComparer.OrdinalIgnoreCase))
            .OrderByDescending(memory => memory.CreatedAt)
            .FirstOrDefault());

        static string[] Words(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
    }

    /// <inheritdoc />
    public Task<bool?> ExistsAsync(
        string tenantId,
        string userId,
        string memoryId,
        CancellationToken cancellationToken = default)
        => Task.FromResult<bool?>(
            _memories.TryGetValue(memoryId, out var memory)
            && memory.TenantId.Equals(tenantId, StringComparison.Ordinal)
            && memory.UserId.Equals(userId, StringComparison.Ordinal));

    /// <summary>
    /// Fraction of distinct query words present in the memory content as whole words — a
    /// deliberately simple relevance signal (no stemming, no ranking
    /// beyond term coverage). Adequate as the always-on baseline; the
    /// vector backend is where real semantic recall comes from once a
    /// VectorStorage module is enabled.
    /// </summary>
    private double ScoreMatch(string content, HashSet<string> terms)
    {
        if (terms.Count == 0)
        {
            return 0;
        }

        var contentTokens = _analyzer.Terms(content);
        var hits = terms.Count(contentTokens.Contains);
        return (double)hits / terms.Count;
    }
}

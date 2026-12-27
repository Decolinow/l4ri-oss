using System.Diagnostics;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;

namespace Lari.AI.Runtime.Memory.Application;

/// <summary>
/// Counts the long-term memory operations (<c>lari.memory.operations{operation, outcome}</c>) and times the searches
/// (<c>lari.memory.search.duration</c>) around any <see cref="IMemoryService"/>. The operation is search, write or delete and
/// the outcome ok or error; a cancelled call is neither (the caller left). No tenant, user, agent or query ever becomes a label.
/// </summary>
public sealed class InstrumentedMemoryService : IMemoryService
{
    private readonly IMemoryService _inner;

    /// <summary>Creates the service that records telemetry for the calls to <paramref name="inner"/>.</summary>
    public InstrumentedMemoryService(IMemoryService inner) => _inner = inner;

    /// <inheritdoc />
    public Task<UserMemory> SaveAsync(
        string tenantId, string userId, SaveMemoryCommand command, AgentId? agentId = null, CancellationToken cancellationToken = default)
        => MeasureAsync("write", () => _inner.SaveAsync(tenantId, userId, command, agentId, cancellationToken), cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<MemorySearchResult>> SearchAsync(
        string tenantId, string userId, string query, string? sessionId = null, int limit = 5, AgentId? agentId = null, CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            var results = await MeasureAsync(
                "search", () => _inner.SearchAsync(tenantId, userId, query, sessionId, limit, agentId, cancellationToken), cancellationToken);
            return results;
        }
        finally
        {
            LariDiagnostics.MemorySearchDurationHistogram.Record(Stopwatch.GetElapsedTime(started).TotalSeconds);
        }
    }

    /// <inheritdoc />
    public Task<UserMemory?> UpdateAsync(
        string tenantId, string userId, string memoryId, UpdateMemoryCommand command, AgentId? agentId = null, CancellationToken cancellationToken = default)
        => MeasureAsync("write", () => _inner.UpdateAsync(tenantId, userId, memoryId, command, agentId, cancellationToken), cancellationToken);

    /// <inheritdoc />
    public Task<bool> DeleteAsync(string tenantId, string userId, string memoryId, CancellationToken cancellationToken = default)
        => MeasureAsync("delete", () => _inner.DeleteAsync(tenantId, userId, memoryId, cancellationToken), cancellationToken);

    /// <inheritdoc />
    public Task<UserMemory?> GetAsync(string tenantId, string userId, string memoryId, CancellationToken cancellationToken = default)
        => _inner.GetAsync(tenantId, userId, memoryId, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<MemoryAuditEntry>> ListByUserAsync(string tenantId, string userId, int limit = 200, CancellationToken cancellationToken = default)
        => _inner.ListByUserAsync(tenantId, userId, limit, cancellationToken);

    /// <inheritdoc />
    public Task<int> DeleteAllForUserAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
        => MeasureAsync("delete", () => _inner.DeleteAllForUserAsync(tenantId, userId, cancellationToken), cancellationToken);

    private static async Task<T> MeasureAsync<T>(string operation, Func<Task<T>> call, CancellationToken cancellationToken)
    {
        // The span carries no tenant, user, query or content.
        using var activity = LariDiagnostics.ActivitySource.StartActivity("memory." + operation);
        try
        {
            var result = await call();
            LariDiagnostics.MemoryOperationsCounter.Add(
                1,
                new KeyValuePair<string, object?>("operation", operation),
                new KeyValuePair<string, object?>("outcome", "ok"));
            return result;
        }
        catch (Exception exception) when (!(exception is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            activity?.SetStatus(ActivityStatusCode.Error);
            LariDiagnostics.MemoryOperationsCounter.Add(
                1,
                new KeyValuePair<string, object?>("operation", operation),
                new KeyValuePair<string, object?>("outcome", "error"));
            throw;
        }
    }
}

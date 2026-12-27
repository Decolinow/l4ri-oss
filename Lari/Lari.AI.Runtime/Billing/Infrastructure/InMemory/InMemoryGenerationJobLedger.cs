using System.Collections.Concurrent;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;

namespace Lari.AI.Runtime.Billing.Infrastructure.InMemory;

/// <summary>Process-local <see cref="IGenerationJobLedger"/>, for local development and tests; it forgets the jobs when the process stops.</summary>
public sealed class InMemoryGenerationJobLedger(TimeProvider? time = null) : IGenerationJobLedger
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<(string Tenant, string Provider, string Id), GenerationJobRecord> _jobs = new();

    private static (string, string, string) KeyOf(string tenantId, string providerName, string requestId)
        => (tenantId.ToUpperInvariant(), providerName.ToUpperInvariant(), requestId);

    /// <inheritdoc />
    public ValueTask RegisterAsync(GenerationJobRecord job, CancellationToken cancellationToken = default)
    {
        _jobs.TryAdd(KeyOf(job.TenantId, job.ProviderName, job.ProviderRequestId), job);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<GenerationJobRecord?> GetAsync(
        string tenantId, string providerName, string providerRequestId, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(_jobs.GetValueOrDefault(KeyOf(tenantId, providerName, providerRequestId))?.WithoutExpiredProviderData(_time.GetUtcNow()));

    /// <inheritdoc />
    public ValueTask<bool> MarkFetchedAsync(
        string tenantId, string providerName, string providerRequestId, DateTimeOffset fetchedAt, CancellationToken cancellationToken = default)
        => CloseAsync(tenantId, providerName, providerRequestId, GenerationJobLedgerState.Fetched, fetchedAt, cancellationToken);

    /// <inheritdoc />
    public ValueTask<bool> CloseAsync(
        string tenantId, string providerName, string providerRequestId, GenerationJobLedgerState state, DateTimeOffset closedAt,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(state, GenerationJobLedgerState.Pending);
        var key = KeyOf(tenantId, providerName, providerRequestId);
        while (_jobs.TryGetValue(key, out var job))
        {
            if (job.State != GenerationJobLedgerState.Pending)
            {
                return ValueTask.FromResult(true);
            }

            var closed = job with { State = state, FetchedAt = closedAt, ProtectedProviderData = null, ProviderDataIv = null };
            if (_jobs.TryUpdate(key, closed, job))
            {
                return ValueTask.FromResult(true);
            }
        }

        return ValueTask.FromResult(false);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<GenerationJobRecord>> ListPendingAsync(
        string tenantId, DateTimeOffset submittedBefore, int limit, CancellationToken cancellationToken = default)
        => List(job => string.Equals(job.TenantId, tenantId, StringComparison.OrdinalIgnoreCase), submittedBefore, limit);

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<GenerationJobRecord>> ListStalePendingAsync(
        DateTimeOffset submittedBefore, int limit, CancellationToken cancellationToken = default)
        => List(_ => true, submittedBefore, limit);

    /// <inheritdoc />
    public ValueTask<bool> ReplaceProviderDataAsync(
        string tenantId, string providerName, string providerRequestId, string expectedCipherText, string cipherText, string iv,
        CancellationToken cancellationToken = default)
    {
        var key = KeyOf(tenantId, providerName, providerRequestId);
        return ValueTask.FromResult(
            _jobs.TryGetValue(key, out var job)
            && job.State == GenerationJobLedgerState.Pending
            && job.ProtectedProviderData == expectedCipherText
            && _jobs.TryUpdate(key, job with { ProtectedProviderData = cipherText, ProviderDataIv = iv }, job));
    }

    /// <inheritdoc />
    public ValueTask<int> ClearExpiredProviderDataAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var cleared = 0;
        foreach (var (key, job) in _jobs)
        {
            if (job.ProtectedProviderData is not null && job.ExpiresAt is { } expires && expires <= now
                && _jobs.TryUpdate(key, job with { ProtectedProviderData = null, ProviderDataIv = null }, job))
            {
                cleared++;
            }
        }

        return ValueTask.FromResult(cleared);
    }

    private ValueTask<IReadOnlyList<GenerationJobRecord>> List(Func<GenerationJobRecord, bool> scope, DateTimeOffset submittedBefore, int limit)
    {
        var now = _time.GetUtcNow();
        IReadOnlyList<GenerationJobRecord> pending = _jobs.Values
            .Where(job => scope(job) && job.State == GenerationJobLedgerState.Pending && job.SubmittedAt < submittedBefore)
            .OrderBy(job => job.SubmittedAt)
            .Take(Math.Max(0, limit))
            .Select(job => job.WithoutExpiredProviderData(now))
            .ToArray();
        return ValueTask.FromResult(pending);
    }
}

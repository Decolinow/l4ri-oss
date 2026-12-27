using Lari.AI.Core.Billing.Domain;

namespace Lari.AI.Core.Billing.Ports;

/// <summary>
/// Durable record of the generation jobs sent to providers: written when a job is submitted, closed when its result is fetched.
/// It carries the input-image count that the cost of the result needs, and lists the jobs that were never fetched.
/// </summary>
public interface IGenerationJobLedger
{
    /// <summary>Records a submitted job as pending. A job with the same tenant, provider and request id is left as it is.</summary>
    ValueTask RegisterAsync(GenerationJobRecord job, CancellationToken cancellationToken = default);

    /// <summary>The job of the tenant, provider and request id, or <see langword="null"/> when it was never registered.</summary>
    ValueTask<GenerationJobRecord?> GetAsync(
        string tenantId, string providerName, string providerRequestId, CancellationToken cancellationToken = default);

    /// <summary>Closes the job as fetched; <see langword="false"/> when it is unknown. The provider data of the job is dropped.</summary>
    ValueTask<bool> MarkFetchedAsync(
        string tenantId, string providerName, string providerRequestId, DateTimeOffset fetchedAt, CancellationToken cancellationToken = default);

    /// <summary>
    /// Closes a pending job as <paramref name="state"/> (any state but <see cref="GenerationJobLedgerState.Pending"/>) and drops its
    /// provider data; <see langword="false"/> when the job is unknown. A job that is already closed keeps its first state.
    /// </summary>
    ValueTask<bool> CloseAsync(
        string tenantId, string providerName, string providerRequestId, GenerationJobLedgerState state, DateTimeOffset closedAt,
        CancellationToken cancellationToken = default);

    /// <summary>Pending jobs of every tenant submitted before <paramref name="submittedBefore"/>, oldest first, at most <paramref name="limit"/>.</summary>
    ValueTask<IReadOnlyList<GenerationJobRecord>> ListStalePendingAsync(
        DateTimeOffset submittedBefore, int limit, CancellationToken cancellationToken = default);

    /// <summary>Drops the provider data of every job whose expiry has passed; returns how many jobs it was dropped from.</summary>
    ValueTask<int> ClearExpiredProviderDataAsync(DateTimeOffset now, CancellationToken cancellationToken = default);

    /// <summary>Pending jobs of the tenant submitted before <paramref name="submittedBefore"/>, oldest first, at most <paramref name="limit"/>.</summary>
    ValueTask<IReadOnlyList<GenerationJobRecord>> ListPendingAsync(
        string tenantId, DateTimeOffset submittedBefore, int limit, CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces the encrypted provider data of a pending job with <paramref name="cipherText"/> and <paramref name="iv"/>, only when the
    /// stored data still is <paramref name="expectedCipherText"/> (so a job that closed or changed meanwhile is left alone); the
    /// re-encryption of the stored secrets after a key rotation uses it. <see langword="false"/> when nothing was replaced, and for a
    /// ledger that does not support it.
    /// </summary>
    ValueTask<bool> ReplaceProviderDataAsync(
        string tenantId, string providerName, string providerRequestId, string expectedCipherText, string cipherText, string iv,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult(false);
}

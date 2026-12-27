using System.Text.Json;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Distribution.Application;
using Lari.AI.Distribution.Contracts;
using Lari.AI.Distribution.Domain;
using Lari.AI.Distribution.Ports;
using Lari.AI.Distribution.Memory.Contracts;

namespace Lari.AI.Distribution.Memory.Application;

/// <summary>
/// Control-plane side <see cref="IMemoryResultRanker"/>: resolves this
/// tenant's bound <see cref="DistributionTarget"/> for the <c>"memory"</c>
/// capability (falling back to the capability's default target), signs a
/// <see cref="TenantClaim"/> with that target's <c>ServiceToken</c>, and
/// dispatches the <c>"rank"</c> operation over
/// <see cref="IModuleInvocationClient"/> — mirroring
/// <c>RemoteRagService</c> for the Memory capability. Bound to one tenant for its lifetime.
/// </summary>
public sealed class RemoteMemoryResultRanker(
    string tenantId,
    IDistributionTenantBindingStore tenantBindingStore,
    IDistributionTargetCatalog targetCatalog,
    ITenantClaimSigner claimSigner,
    IModuleInvocationClient invocationClient) : IQueryAwareMemoryResultRanker
{
    private const string Capability = "memory";
    private const string Operation = "rank";
    private const int SchemaVersion = 1;

    /// <summary>
    /// Advertises the pilot worker's ranker (<c>FusedMemoryRanker</c>,
    /// <see cref="MemoryRankingStrategyKind.WeightedFusion"/>). A real host
    /// wiring a differently-typed worker pool would surface that ranker's
    /// strategy here instead; the value is metadata for callers/audit, never
    /// a wire parameter — the worker resolves its own strategy from the
    /// tenant's <see cref="MemoryRankingPolicy"/>.
    /// </summary>
    public MemoryRankingStrategyKind Strategy => MemoryRankingStrategyKind.WeightedFusion;

    /// <summary>
    /// The path the memory search takes: the call to the worker is awaited and follows the cancellation of the search. The worker
    /// ranks by the policy alone, so <paramref name="query"/> is not sent.
    /// </summary>
    public Task<IReadOnlyList<MemorySearchResult>> RankAsync(
        IReadOnlyDictionary<string, IReadOnlyList<MemorySearchResult>> resultsByBackend,
        MemoryRankingPolicy policy,
        string query,
        CancellationToken cancellationToken = default)
        => RankCoreAsync(resultsByBackend, policy, cancellationToken);

    /// <summary>
    /// The <see cref="IMemoryResultRanker.Rank"/> port is synchronous, so this
    /// blocks until the remote call completes. The async path uses
    /// <c>ConfigureAwait(false)</c> so its continuations never return to the
    /// caller's <see cref="SynchronizationContext"/>, which would deadlock a
    /// thread blocked here.
    /// </summary>
    public IReadOnlyList<MemorySearchResult> Rank(
        IReadOnlyDictionary<string, IReadOnlyList<MemorySearchResult>> resultsByBackend,
        MemoryRankingPolicy policy)
        => RankCoreAsync(resultsByBackend, policy).GetAwaiter().GetResult();

    private async Task<IReadOnlyList<MemorySearchResult>> RankCoreAsync(
        IReadOnlyDictionary<string, IReadOnlyList<MemorySearchResult>> resultsByBackend,
        MemoryRankingPolicy policy,
        CancellationToken cancellationToken = default)
    {
        var payload = new MemoryRankRequestPayload(
            SchemaVersion,
            ConversationKey: Guid.NewGuid().ToString("N"),
            resultsByBackend,
            policy);

        var target = await ResolveTargetAsync(cancellationToken).ConfigureAwait(false);
        var claim = claimSigner.Sign(tenantId, Capability, Operation, target.Name, target.ServiceToken);
        var request = new ModuleInvocationRequest(
            tenantId,
            Capability,
            Operation,
            Guid.NewGuid().ToString("N"),
            claim,
            JsonSerializer.SerializeToUtf8Bytes(payload),
            IsIdempotent: true); // Ranking is a pure computation: re-running it has no side effects.

        var response = await invocationClient.InvokeAsync(target, request, cancellationToken).ConfigureAwait(false);
        if (!response.Success)
        {
            throw new DistributionException(
                response.ErrorCode ?? "memory-remote-error",
                response.ErrorMessage ?? $"Remote '{Operation}' call to target '{target.Name}' failed.");
        }

        var responsePayload = JsonSerializer.Deserialize<MemoryRankResponsePayload>(response.Payload.Span)
            ?? throw new DistributionException(
                DistributionErrorCode.InvalidRequest,
                $"The '{target.Name}' worker returned an empty response for '{Operation}'.");

        return responsePayload.Ranked;
    }

    private async Task<DistributionTarget> ResolveTargetAsync(CancellationToken cancellationToken)
    {
        var binding = await tenantBindingStore.GetAsync(tenantId, Capability, cancellationToken).ConfigureAwait(false);
        if (binding is not null && targetCatalog.TryGet(Capability, binding.TargetName, out var explicitTarget))
        {
            return explicitTarget;
        }

        return targetCatalog.GetDefault(Capability)
            ?? throw new DistributionTargetNotFoundException(Capability, binding?.TargetName ?? "(none configured)");
    }
}

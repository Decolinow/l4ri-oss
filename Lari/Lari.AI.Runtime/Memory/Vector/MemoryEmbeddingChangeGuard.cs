using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Memory.Vector;

namespace Lari.AI.Runtime.Memory.Vector;

/// <summary>The answer of <see cref="IMemoryEmbeddingChangeGuard.CheckAsync"/>: the change may be saved, or why it may not.</summary>
/// <param name="Allowed">True when the policy may be saved as it is.</param>
/// <param name="Code">The machine code of a refusal (<see cref="MemoryEmbeddingChangeRefusedException.Code"/> or <see cref="ReindexInProgressCode"/>).</param>
/// <param name="Message">The refusal text, naming the old and the new profile and the endpoint that starts the re-embedding.</param>
/// <param name="Current">The profile the vectors of the tenant were made with, when one is recorded.</param>
/// <param name="Requested">The profile the new policy resolves to.</param>
public sealed record MemoryEmbeddingChangeCheck(
    bool Allowed,
    string? Code = null,
    string? Message = null,
    MemoryEmbeddingProfile? Current = null,
    MemoryEmbeddingProfile? Requested = null)
{
    /// <summary>The code of a refusal because a re-embedding is already running.</summary>
    public const string ReindexInProgressCode = "memory_embedding_reindex_in_progress";

    /// <summary>The check that allows the change.</summary>
    public static MemoryEmbeddingChangeCheck Pass { get; } = new(true);
}

/// <summary>
/// How the embedding section of a tenant policy relates to the vectors the tenant already holds: what is used now, what waits for a
/// re-embedding, and whether the host default moved under the recorded profile.
/// </summary>
/// <param name="Policy">The embedding choices stored in the tenant policy (all null when it overrides nothing).</param>
/// <param name="Effective">What the vector tier uses now: the recorded active profile, else the policy or host default.</param>
/// <param name="Source"><c>active</c> (a profile is recorded), <c>policy</c> or <c>host</c> (nothing recorded yet).</param>
/// <param name="Pending">The profile the policy asks for when it differs from the recorded one (a re-embedding is needed), else null.</param>
/// <param name="HostDefault">The host default (<c>Rag:DefaultEmbeddingModule</c>, <c>Memory:EmbeddingDimensions</c>).</param>
/// <param name="HostDefaultChanged">True when the policy leaves the module or the dimensions to the host and the host default is no longer what the recorded profile used.</param>
/// <param name="HasVectorData">True when a profile is recorded (a vector was written).</param>
public sealed record MemoryEmbeddingPolicyView(
    MemoryEmbeddingPolicy Policy,
    MemoryEmbeddingProfile Effective,
    string Source,
    MemoryEmbeddingProfile? Pending,
    MemoryEmbeddingProfile HostDefault,
    bool HostDefaultChanged,
    bool HasVectorData);

/// <summary>
/// Refuses a change of the tenant embedding policy that would put vectors of another model or length next to the ones already stored.
/// A tenant that has written no vector yet may change freely (the profile is recorded at the first write).
/// </summary>
public interface IMemoryEmbeddingChangeGuard
{
    /// <summary>
    /// Decides whether <paramref name="newPolicy"/> may replace the stored embedding policy of the tenant. A policy equal to the stored one
    /// always passes; a different one passes when the tenant holds no vectors or when it resolves to the recorded profile; otherwise it is
    /// refused (also while a re-embedding runs). Nothing is saved or changed.
    /// </summary>
    ValueTask<MemoryEmbeddingChangeCheck> CheckAsync(string tenantId, MemoryEmbeddingPolicy? newPolicy, CancellationToken cancellationToken = default);

    /// <summary>Describes the stored policy of the tenant against the recorded profile (the effective values and the pending change).</summary>
    ValueTask<MemoryEmbeddingPolicyView> DescribeAsync(string tenantId, CancellationToken cancellationToken = default);
}

/// <summary><see cref="IMemoryEmbeddingChangeGuard"/> over the tenant memory policy, the durable embedding state and the profile resolver.</summary>
public sealed class MemoryEmbeddingChangeGuard(
    IMemoryPolicyStore policies,
    IMemoryEmbeddingStateStore states,
    IMemoryEmbeddingProfileResolver resolver,
    IMemoryAuditStore? audit = null) : IMemoryEmbeddingChangeGuard
{
    /// <summary>How many pages of live memories are read to find a memory that reached the vector tier (300 memories per page).</summary>
    private const int LegacyScanPages = 5;

    /// <summary>The route that starts the re-embedding, named in the refusal.</summary>
    public const string ReindexRoute = "POST /api/admin/memory/embedding/reindex";

    /// <summary>The policy with every field trimmed and an empty one as null, so two spellings of the same choice are equal.</summary>
    public static MemoryEmbeddingPolicy Normalize(MemoryEmbeddingPolicy? policy)
        => new(
            string.IsNullOrWhiteSpace(policy?.Module) ? null : policy!.Module!.Trim().ToLowerInvariant(),
            string.IsNullOrWhiteSpace(policy?.Model) ? null : policy!.Model!.Trim(),
            policy?.Dimensions);

    /// <summary>True when both policies make the same choice (ignoring case of the module and the model, empty and null alike).</summary>
    public static bool SamePolicy(MemoryEmbeddingPolicy? left, MemoryEmbeddingPolicy? right)
    {
        var a = Normalize(left);
        var b = Normalize(right);
        return string.Equals(a.Module, b.Module, StringComparison.Ordinal)
               && string.Equals(a.Model, b.Model, StringComparison.OrdinalIgnoreCase)
               && a.Dimensions == b.Dimensions;
    }

    /// <inheritdoc />
    public async ValueTask<MemoryEmbeddingChangeCheck> CheckAsync(
        string tenantId, MemoryEmbeddingPolicy? newPolicy, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        var stored = (await policies.GetAsync(tenantId, cancellationToken)).Embedding;
        if (SamePolicy(stored, newPolicy))
        {
            return MemoryEmbeddingChangeCheck.Pass;
        }

        var state = await states.GetAsync(tenantId, cancellationToken);
        state = await RecordLegacyProfileAsync(tenantId, state, cancellationToken) ?? state;
        var requested = resolver.ProfileOf(newPolicy);
        if (state?.Run is { IsActive: true } run)
        {
            return new MemoryEmbeddingChangeCheck(
                false,
                MemoryEmbeddingChangeCheck.ReindexInProgressCode,
                $"A {(run.Mode == MemoryReindexMode.Backfill ? "backfill" : "re-embedding")} of the memory vectors is running: wait for it to finish or cancel it before changing the embedding.",
                state.Active,
                requested);
        }

        if (state?.Active is not { } active || active.SameEmbedding(requested))
        {
            // No vector was written yet (the profile is recorded at the first write), or the new policy resolves to what is recorded.
            return new MemoryEmbeddingChangeCheck(true, Current: state?.Active, Requested: requested);
        }

        return new MemoryEmbeddingChangeCheck(
            false,
            MemoryEmbeddingChangeRefusedException.Code,
            $"The vectors of this tenant's memories were made with {active.Describe()}; the new embedding is {requested.Describe()}. "
            + $"Vectors of two models cannot be mixed, so the existing memories must be re-embedded first: start it with {ReindexRoute}.",
            active,
            requested);
    }

    /// <summary>
    /// A host upgraded from a version that kept no embedding state has vectors in generation 0 and no recorded profile, so the first write
    /// after the upgrade would record whatever policy is saved by then, and a policy changed before that write would read the old
    /// collection with another model. When no profile is recorded but a live memory of the tenant reached the vector tier, the profile in
    /// force (the saved policy, else the host default) is recorded now. Returns the new state, or null when nothing was recorded.
    /// </summary>
    private async ValueTask<MemoryEmbeddingState?> RecordLegacyProfileAsync(
        string tenantId, MemoryEmbeddingState? state, CancellationToken cancellationToken)
    {
        if (audit is null || state?.Active is not null || !await HasVectorTierMemoryAsync(tenantId, cancellationToken))
        {
            return null;
        }

        await resolver.ResolveAsync(tenantId, forWrite: true, cancellationToken);
        return await states.GetAsync(tenantId, cancellationToken);
    }

    private async ValueTask<bool> HasVectorTierMemoryAsync(string tenantId, CancellationToken cancellationToken)
    {
        MemoryMapCursor? after = null;
        for (var page = 0; page < LegacyScanPages; page++)
        {
            var result = await audit!.QueryLiveWritesAsync(
                tenantId, new MemoryMapQuery(null, Limit: MemoryMapQuery.MaximumLimit, After: after), cancellationToken);
            if (result.Items.Any(entry => entry.Tiers is { } tiers && tiers.Contains(MemoryTierKind.Vector)))
            {
                return true;
            }

            if (result.Next is null)
            {
                return false;
            }

            after = result.Next;
        }

        return false;
    }

    /// <inheritdoc />
    public async ValueTask<MemoryEmbeddingPolicyView> DescribeAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        var stored = Normalize((await policies.GetAsync(tenantId, cancellationToken)).Embedding);
        var state = await states.GetAsync(tenantId, cancellationToken);
        state = await RecordLegacyProfileAsync(tenantId, state, cancellationToken) ?? state;
        var wanted = resolver.ProfileOf(stored);
        var host = resolver.HostDefault;
        if (state?.Active is not { } active)
        {
            return new MemoryEmbeddingPolicyView(
                stored, wanted, new MemoryEmbeddingPolicy().Equals(stored) ? "host" : "policy", null, host, false, false);
        }

        var pending = active.SameEmbedding(wanted) ? null : wanted;
        var moduleFromHost = stored.Module is null && !string.Equals(active.Module ?? string.Empty, host.Module ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        var dimensionsFromHost = stored.Dimensions is null && active.Dimensions != host.Dimensions;
        return new MemoryEmbeddingPolicyView(stored, active, "active", pending, host, moduleFromHost || dimensionsFromHost, true);
    }
}

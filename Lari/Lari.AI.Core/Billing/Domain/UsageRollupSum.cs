namespace Lari.AI.Core.Billing.Domain;

/// <summary>What a budget counts of the rolled days, per kind, user, agent and currency.</summary>
/// <param name="Kind">Ledger or generation.</param>
/// <param name="UserId">The user, "" for none.</param>
/// <param name="AgentId">The agent, "" for none.</param>
/// <param name="Currency">The currency of <paramref name="Cost"/>.</param>
/// <param name="Tokens">The tokens.</param>
/// <param name="Cost">The cost.</param>
/// <param name="CacheReadTokens">The cache read tokens.</param>
/// <param name="CacheWriteTokens">The cache write tokens.</param>
public sealed record UsageRollupSum(
    UsageRollupKind Kind, string UserId, string AgentId, string Currency, long Tokens, decimal Cost, long CacheReadTokens, long CacheWriteTokens)
{
    /// <summary>
    /// Sums the rows a budget counts: generation rows and ledger rows, without the calls with no price
    /// (<see cref="EmbeddingUsagePurpose.GenerationUnpriced"/>) and without the sessions-started rows. It is the rule every store's sum follows.
    /// </summary>
    public static IReadOnlyList<UsageRollupSum> Fold(IEnumerable<UsageRollupRow> rows)
        => rows
            .Where(row => row.Kind == UsageRollupKind.Generation
                || (row.Kind == UsageRollupKind.Ledger && row.Purpose != (int)EmbeddingUsagePurpose.GenerationUnpriced))
            .GroupBy(row => (row.Kind, row.UserId, row.AgentId, row.Currency))
            .Select(group => new UsageRollupSum(
                group.Key.Kind, group.Key.UserId, group.Key.AgentId, group.Key.Currency,
                group.Sum(row => row.Measures.Tokens), group.Sum(row => row.Measures.Cost),
                group.Sum(row => row.Measures.CacheReadTokens), group.Sum(row => row.Measures.CacheWriteTokens)))
            .ToArray();
}

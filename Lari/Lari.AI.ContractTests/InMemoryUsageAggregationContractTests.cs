using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.ContractTests;

/// <summary>
/// The oracle contract against the in-memory stores (no infrastructure), and against a store that implements only the original members,
/// so that every new member runs as the default interface member.
/// </summary>
public sealed class InMemoryUsageAggregationOracleTests
{
    [Fact]
    public Task LedgerAggregationEqualsTheFold() => UsageAggregationContract.LedgerAggregationEqualsTheFoldAsync(new InMemoryEmbeddingUsageStore());

    [Fact]
    public Task LedgerReconciliationEqualsTheFold() => UsageAggregationContract.LedgerReconciliationEqualsTheFoldAsync(new InMemoryEmbeddingUsageStore());

    [Fact]
    public Task LedgerSumByBrandEqualsTheFold() => UsageAggregationContract.LedgerSumByBrandEqualsTheFoldAsync(new InMemoryEmbeddingUsageStore());

    [Fact]
    public Task LedgerRowsKeepTheAgentName() => UsageAggregationContract.LedgerRowsKeepTheAgentNameAsync(new InMemoryEmbeddingUsageStore());

    [Fact]
    public Task LedgerRowsKeepTheServiceTier() => UsageAggregationContract.LedgerRowsKeepTheServiceTierAsync(new InMemoryEmbeddingUsageStore());

    [Fact]
    public Task LedgerDeleteBeforeHonoursTheLimitAndTheTenant() => UsageAggregationContract.LedgerDeleteBeforeHonoursTheLimitAndTheTenantAsync(new InMemoryEmbeddingUsageStore());

    [Fact]
    public Task LedgerUpdateCostsRewritesTheCostFieldsInPlace() => UsageAggregationContract.LedgerUpdateCostsRewritesTheCostFieldsInPlaceAsync(new InMemoryEmbeddingUsageStore());

    [Fact]
    public Task DeleteByIdsRemovesTheListedRowsOfTheTenant()
        => UsageAggregationContract.DeleteByIdsRemovesTheListedRowsOfTheTenantAsync(new InMemoryEmbeddingUsageStore(), new InMemoryGenerationUsageStore());

    [Fact]
    public Task GenerationAggregationEqualsTheFold() => UsageAggregationContract.GenerationAggregationEqualsTheFoldAsync(new InMemoryGenerationUsageStore());

    [Fact]
    public Task GenerationKeysetPagingAndDeleteBefore() => UsageAggregationContract.GenerationKeysetPagingAndDeleteBeforeAsync(new InMemoryGenerationUsageStore());

    [Fact]
    public async Task AStoreThatOnlyPagesGetsTheSameAnswersFromTheDefaultMembers()
    {
        var inner = new InMemoryEmbeddingUsageStore();
        var pagingOnly = new PagingOnlyLedger(inner);
        await UsageAggregationContract.LedgerAggregationEqualsTheFoldAsync(pagingOnly);
        await UsageAggregationContract.LedgerSumByBrandEqualsTheFoldAsync(pagingOnly);
        await UsageAggregationContract.LedgerReconciliationEqualsTheFoldAsync(pagingOnly);
    }

    /// <summary>Implements only the original members, so every new one runs as the default interface member.</summary>
    private sealed class PagingOnlyLedger(InMemoryEmbeddingUsageStore inner) : IEmbeddingUsageStore
    {
        public ValueTask RecordAsync(EmbeddingUsageRecord record, CancellationToken cancellationToken = default) => inner.RecordAsync(record, cancellationToken);

        public ValueTask<IReadOnlyList<EmbeddingUsageRecord>> ListAsync(
            string tenantId, string? userId = null, string? agentId = null, DateTimeOffset? since = null, DateTimeOffset? until = null,
            int limit = 5000, CancellationToken cancellationToken = default)
            => inner.ListAsync(tenantId, userId, agentId, since, until, limit, cancellationToken);

        public ValueTask<IReadOnlyList<EmbeddingUsageRecord>> ListPageAsync(
            string tenantId, DateTimeOffset? since, DateTimeOffset? until, UsagePageCursor? after, int pageSize,
            CancellationToken cancellationToken = default)
            => inner.ListPageAsync(tenantId, since, until, after, pageSize, cancellationToken);
    }
}

public sealed class InMemorySessionsCreatedCountTests
{
    [Fact]
    public Task CountsEqualTheFold() => UsageAggregationContract.SessionsCreatedEqualsTheFoldAsync(new InMemoryChatStore());
}

using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Billing;

/// <summary>MongoDB-backed <see cref="IBudgetStore"/> over the <c>budgets</c> collection; the <see cref="LariBudget"/> is stored directly and every lookup is scoped by tenant.</summary>
public sealed class MongoBudgetStore : IBudgetStore, IMongoCollectionMigration
{
    private readonly IMongoCollection<LariBudget> _budgets;

    /// <summary>Binds the store to the <c>budgets</c> collection of <paramref name="database"/>.</summary>
    /// <param name="database">The Mongo database that owns the collection.</param>
    public MongoBudgetStore(IMongoDatabase database)
    {
        _budgets = database.GetCollection<LariBudget>("budgets");
    }

    /// <inheritdoc/>
    /// <remarks>Creates a non-unique index on (tenant id, user id).</remarks>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        await _budgets.Indexes.CreateOneAsync(
            new CreateIndexModel<LariBudget>(
                Builders<LariBudget>.IndexKeys
                    .Ascending(b => b.TenantId)
                    .Ascending(b => b.UserId)),
            cancellationToken: cancellationToken);
    }

    /// <inheritdoc/>
    public async ValueTask<LariBudget?> GetAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default)
        => await _budgets.Find(budget =>
                budget.Id == id
                && budget.TenantId == tenantId)
            .FirstOrDefaultAsync(cancellationToken);

    /// <inheritdoc/>
    /// <remarks>Sorted by user id, then limit type.</remarks>
    public async ValueTask<IReadOnlyList<LariBudget>> ListAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
        => await _budgets.Find(budget => budget.TenantId == tenantId)
            .SortBy(budget => budget.UserId)
            .ThenBy(budget => budget.LimitType)
            .ToListAsync(cancellationToken);

    /// <inheritdoc/>
    /// <remarks>Replaces the document with the same id and tenant, inserting it when absent.</remarks>
    public async ValueTask UpsertAsync(
        LariBudget budget,
        CancellationToken cancellationToken = default)
    {
        await _budgets.ReplaceOneAsync(
            current =>
                current.Id == budget.Id
                && current.TenantId == budget.TenantId,
            budget,
            new ReplaceOptions { IsUpsert = true },
            cancellationToken);
    }

    /// <inheritdoc/>
    public async ValueTask<bool> DeleteAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        var result = await _budgets.DeleteOneAsync(
            budget => budget.Id == id && budget.TenantId == tenantId,
            cancellationToken);
        return result.DeletedCount > 0;
    }
}

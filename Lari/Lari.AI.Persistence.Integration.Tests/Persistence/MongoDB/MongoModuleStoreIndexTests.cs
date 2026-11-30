using Lari.AI.Core.Modules.Domain;
using Lari.AI.Persistence.MongoDB.Modules;
using Lari.AI.Persistence.MongoDB.Rag;
using MongoDB.Bson;
using MongoDB.Driver;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// The indexes of the module enablement and RAG document collections against a real server, and the query plans of the reads that a
/// profiler run found as collection scans: the collated enablement read and the RAG document counts by status.
/// </summary>
public sealed class MongoModuleStoreIndexTests : IAsyncLifetime
{
    private IMongoDatabase? _database;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(IntegrationInfrastructure.UniqueDatabaseName("lari_it_module_idx"));
        if (_database is null) return;
        var enablement = new MongoModuleEnablementStore(_database);
        var rag = new MongoRagCatalogStore(_database);
        if (!await IntegrationInfrastructure.TryRunMongoMigrationAsync(async () =>
            {
                await enablement.MigrateAsync(CancellationToken.None);
                await rag.MigrateAsync(CancellationToken.None);
            }))
        {
            _database = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_database is not null) await IntegrationInfrastructure.TryDropMongoDatabaseAsync(_database);
    }

    private async Task<List<string>> IndexNamesAsync(string collection)
        => (await (await _database!.GetCollection<BsonDocument>(collection).Indexes.ListAsync(Ct)).ToListAsync(Ct))
            .Select(index => index["name"].AsString).ToList();

    private async Task<string> ExplainAsync(BsonDocument find)
    {
        var explain = await _database!.RunCommandAsync<BsonDocument>(
            new BsonDocument { { "explain", find }, { "verbosity", "queryPlanner" } }, cancellationToken: Ct);
        return explain["queryPlanner"]["winningPlan"].ToJson();
    }

    [Fact]
    public async Task ModuleEnablement_HasBothIndexesAndMigrationIsIdempotent()
    {
        if (_database is null) Assert.Skip("MongoDB is not reachable.");
        await new MongoModuleEnablementStore(_database).MigrateAsync(Ct);

        var names = await IndexNamesAsync("module_enablement");

        Assert.Contains("TenantId_1_ModuleName_1", names);
        Assert.Single(names, name => name == "ix_module_enablement_tenant_module_ci");
    }

    [Fact]
    public async Task ModuleEnablement_TheCollatedReadUsesAnIndexNotACollectionScan()
    {
        if (_database is null) Assert.Skip("MongoDB is not reachable.");
        var store = new MongoModuleEnablementStore(_database);
        await store.UpsertAsync(new ModuleEnablementRecord("t1", "rag", true, DateTimeOffset.UtcNow, "test"), Ct);

        var plan = await ExplainAsync(new BsonDocument
        {
            { "find", "module_enablement" },
            { "filter", new BsonDocument { { "TenantId", "t1" }, { "ModuleName", "rag" } } },
            { "collation", new BsonDocument { { "locale", "en" }, { "strength", 2 } } },
        });

        Assert.Contains("IXSCAN", plan);
        Assert.DoesNotContain("COLLSCAN", plan);
        Assert.True((await store.GetAsync("t1", "RAG", Ct)).IsEnabled);
    }

    [Fact]
    public async Task RagDocuments_TheCountByStatusUsesAnIndexNotACollectionScan()
    {
        if (_database is null) Assert.Skip("MongoDB is not reachable.");
        Assert.Contains("ix_rag_documents_status_warning", await IndexNamesAsync("rag_documents"));

        var plan = await ExplainAsync(new BsonDocument
        {
            { "count", "rag_documents" },
            { "query", new BsonDocument { { "Status", 1 }, { "Warning", "graph_incomplete" } } },
        });

        Assert.DoesNotContain("COLLSCAN", plan);
    }
}

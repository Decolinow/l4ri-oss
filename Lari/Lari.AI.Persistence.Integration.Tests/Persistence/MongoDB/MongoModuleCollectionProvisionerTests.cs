using Lari.AI.Core.Modules.Domain;
using Lari.AI.Persistence.MongoDB.Modules;
using MongoDB.Bson;
using MongoDB.Driver;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// <c>MongoModuleCollectionProvisioner</c>
/// previously had no real consumer â€” nothing populated
/// <see cref="ModuleDescriptor.Collections"/>. It now provisions
/// `Lari.AI.Persistence.MongoDB.Rag`'s indexes (see
/// <c>LariMongoRagExtensions.AddLariMongoRagCatalogStore</c>). This test
/// exercises the provisioner directly against a real MongoDB instance,
/// including the compound-index case (<see cref="ModuleIndexRequirement"/>'s
/// new multi-field shape) the generic <c>ModuleIndexRequirement(string, ...)</c>
/// shorthand can't express.
/// </summary>
public sealed class MongoModuleCollectionProvisionerTests
{
    [Fact]
    public async Task ProvisionAsync_CreatesACompoundUniqueIndex()
    {
        var database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_provisioner_test"));
        if (database is null)
        {
            Assert.Skip($"MongoDB at {IntegrationInfrastructure.MongoEndpointForDiagnostics} is not reachable.");
        }

        var provisioner = new MongoModuleCollectionProvisioner(database);
        var requirement = new ModuleCollectionRequirement(
            "rag_collections",
            [
                new ModuleIndexRequirement(
                    [new ModuleIndexField("TenantId"), new ModuleIndexField("Name")],
                    IsUnique: true)
            ]);

        await provisioner.ProvisionAsync(requirement, TestContext.Current.CancellationToken);

        var indexes = await database.GetCollection<BsonDocument>("rag_collections")
            .Indexes.ListAsync(TestContext.Current.CancellationToken);
        var indexDocuments = await indexes.ToListAsync(TestContext.Current.CancellationToken);

        var compoundIndex = indexDocuments.SingleOrDefault(index =>
            index["key"].AsBsonDocument.Names.SequenceEqual(["TenantId", "Name"]));
        Assert.NotNull(compoundIndex);
        Assert.True(compoundIndex!["unique"].AsBoolean);
    }

    [Fact]
    public async Task ProvisionAsync_IsIdempotentWhenCalledTwice()
    {
        var database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_provisioner_test"));
        if (database is null)
        {
            Assert.Skip($"MongoDB at {IntegrationInfrastructure.MongoEndpointForDiagnostics} is not reachable.");
        }

        var provisioner = new MongoModuleCollectionProvisioner(database);
        var requirement = new ModuleCollectionRequirement(
            "rag_documents",
            [new ModuleIndexRequirement([new ModuleIndexField("TenantId"), new ModuleIndexField("CollectionId")])]);

        await provisioner.ProvisionAsync(requirement, TestContext.Current.CancellationToken);
        await provisioner.ProvisionAsync(requirement, TestContext.Current.CancellationToken); // must not throw

        var indexes = await database.GetCollection<BsonDocument>("rag_documents")
            .Indexes.ListAsync(TestContext.Current.CancellationToken);
        var indexDocuments = await indexes.ToListAsync(TestContext.Current.CancellationToken);

        // The default _id index plus exactly one compound index we declared.
        Assert.Equal(2, indexDocuments.Count);
    }

    [Fact]
    public async Task ProvisionAsync_ReconcilesLegacyIndexOptions()
    {
        var database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_provisioner_reconcile_test"));
        if (database is null)
        {
            Assert.Skip($"MongoDB at {IntegrationInfrastructure.MongoEndpointForDiagnostics} is not reachable.");
        }

        var collection = database.GetCollection<BsonDocument>("legacy_indexes");
        await collection.Indexes.CreateOneAsync(
            new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys
                    .Ascending("TenantId")
                    .Ascending("CompanyId")
                    .Ascending("IdempotencyKey"),
                new CreateIndexOptions { Unique = true }),
            cancellationToken: TestContext.Current.CancellationToken);

        var provisioner = new MongoModuleCollectionProvisioner(database);
        await provisioner.ProvisionAsync(
            new ModuleCollectionRequirement(
                "legacy_indexes",
                [new ModuleIndexRequirement(
                    [
                        new ModuleIndexField("TenantId"),
                        new ModuleIndexField("CompanyId"),
                        new ModuleIndexField("IdempotencyKey")
                    ],
                    IsSparse: true)]),
            TestContext.Current.CancellationToken);

        var indexes = await collection.Indexes.ListAsync(TestContext.Current.CancellationToken);
        var indexDocuments = await indexes.ToListAsync(TestContext.Current.CancellationToken);
        var reconciled = indexDocuments.Single(index =>
            index["key"].AsBsonDocument.Names.SequenceEqual(["TenantId", "CompanyId", "IdempotencyKey"]));

        Assert.True(reconciled["sparse"].AsBoolean);
        Assert.False(reconciled.TryGetValue("unique", out var unique) && unique.AsBoolean);
    }
}

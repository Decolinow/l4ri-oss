using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Persistence.MongoDB.Modules;
using Lari.AI.Persistence.MongoDB.Rag;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;
using Xunit;

namespace Lari.AI.Persistence.MongoDB.Tests;

/// <summary>
/// The index definitions behind two hot reads found by a Mongo profiler run: the module enablement read (a collation the unique
/// index did not have) and the RAG document counts by status (no index led by the status). MongoDB uses an index only when the query
/// starts with its leading field and, for a string comparison, when the collation is the same. The live check is the explain of the
/// query (documented in the operations guide); these tests pin the definitions without a server.
/// </summary>
public sealed class ModuleStoreIndexTests
{
    private static BsonDocument Render<T>(IndexKeysDefinition<T> keys)
        => keys.Render(new RenderArgs<T>(BsonSerializer.SerializerRegistry.GetSerializer<T>(), BsonSerializer.SerializerRegistry));

    [Fact]
    public void ModuleEnablement_HasACollatedIndexThatMatchesTheCollationOfTheReads()
    {
        var collated = Assert.Single(MongoModuleEnablementStore.IndexModels, model => model.Options.Name == MongoModuleEnablementStore.CollatedIndexName);

        Assert.Equal(["TenantId", "ModuleName"], Render(collated.Keys).Names.ToArray());
        Assert.NotNull(collated.Options.Collation);
        Assert.Equal("en", collated.Options.Collation.Locale);
        Assert.Equal(CollationStrength.Secondary, collated.Options.Collation.Strength);
        Assert.NotEqual(true, collated.Options.Unique); // rows from before the name was lower-cased must not break the index build
    }

    [Fact]
    public void ModuleEnablement_KeepsTheUniqueIndexOfTheDefaultCollationAndTheTwoNamesDiffer()
    {
        var unique = Assert.Single(MongoModuleEnablementStore.IndexModels, model => model.Options.Unique == true);

        Assert.Null(unique.Options.Collation);
        Assert.Equal(["TenantId", "ModuleName"], Render(unique.Keys).Names.ToArray());
        // Two indexes on the same keys need explicit, different names: the generated name of the first is TenantId_1_ModuleName_1.
        Assert.Null(unique.Options.Name);
        Assert.Equal("ix_module_enablement_tenant_module_ci", MongoModuleEnablementStore.CollatedIndexName);
    }

    [Fact]
    public void RagDocuments_HaveAnIndexLedByTheStatusForTheInstallationWideCounts()
    {
        var keys = Render(MongoRagCatalogStore.StatusWarningKeys());

        Assert.Equal(["Status", "Warning"], keys.Names.ToArray());
        Assert.Equal("ix_rag_documents_status_warning", MongoRagCatalogStore.StatusWarningIndexName);
    }

    [Fact]
    public void RagDocuments_TheCountFiltersStartWithTheLeadingFieldOfTheIndex()
    {
        // CountDocumentsAsync filters by Status, and by Status and Warning: both start with Status.
        var filter = Builders<RagDocumentRecord>.Filter.Eq(document => document.Status, RagDocumentStatus.Ready)
            & Builders<RagDocumentRecord>.Filter.Eq(document => document.Warning, "graph_incomplete");
        var rendered = filter.Render(new RenderArgs<RagDocumentRecord>(
            BsonSerializer.SerializerRegistry.GetSerializer<RagDocumentRecord>(), BsonSerializer.SerializerRegistry));

        Assert.Equal(Render(MongoRagCatalogStore.StatusWarningKeys()).Names.ToArray(), rendered.Names.ToArray());
    }
}

using Lari.AI.Core.Retrieval.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Retrieval.Domain;

public class RagCollectionRecordTests
{
    [Fact]
    public void NewCollection_DefaultsToNullHybridConfigAndEnabledQueryLog()
    {
        var collection = new RagCollectionRecord
        {
            Id = Guid.NewGuid(),
            TenantId = "tenant-1",
            Name = "Docs",
            VectorStoreName = "lari-docs"
        };

        Assert.Null(collection.HybridConfig);
        Assert.True(collection.QueryLogEnabled);
        Assert.Equal(1536, collection.EmbeddingDimensions);
        Assert.True(collection.IsEnabled);
        Assert.Equal(string.Empty, collection.Description);
    }

    [Fact]
    public void With_OverridesHybridConfigAndQueryLogIndependently()
    {
        var collection = new RagCollectionRecord
        {
            Id = Guid.NewGuid(),
            TenantId = "tenant-1",
            Name = "Docs",
            VectorStoreName = "lari-docs"
        } with
        {
            HybridConfig = HybridSearchConfig.CreateDefault() with { KeywordEnabled = true },
            QueryLogEnabled = false
        };

        Assert.NotNull(collection.HybridConfig);
        Assert.True(collection.HybridConfig.KeywordEnabled);
        Assert.False(collection.QueryLogEnabled);
    }
}

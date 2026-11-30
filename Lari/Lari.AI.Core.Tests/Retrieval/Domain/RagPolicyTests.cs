using Lari.AI.Core.Retrieval.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Retrieval.Domain;

public class RagPolicyTests
{
    [Fact]
    public void CreateDefault_GeneratesFreshIdAndAppliesDefaults()
    {
        var first = RagPolicy.CreateDefault("tenant-1", "Strict retrieval");
        var second = RagPolicy.CreateDefault("tenant-1", "Strict retrieval");

        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal("tenant-1", first.TenantId);
        Assert.Equal("Strict retrieval", first.Name);
        Assert.Equal(string.Empty, first.Description);
        Assert.True(first.QueryLogEnabled);
        Assert.NotNull(first.HybridSearch);
        Assert.True(first.HybridSearch.VectorEnabled);
        Assert.Null(first.Chunking);
        Assert.Equal("system", first.UpdatedBy);
    }

    [Fact]
    public void CreateDefault_AppliesOptionalArguments()
    {
        var policy = RagPolicy.CreateDefault(
            "tenant-1",
            "Graph heavy",
            description: "Boost graph traversal",
            updatedBy: "admin-1");

        Assert.Equal("Graph heavy", policy.Name);
        Assert.Equal("Boost graph traversal", policy.Description);
        Assert.Equal("admin-1", policy.UpdatedBy);
    }

    [Fact]
    public void With_OverridesHybridSearchAndQueryLog()
    {
        var policy = RagPolicy.CreateDefault("tenant-1", "Policy")
            with
        {
            QueryLogEnabled = false,
            HybridSearch = HybridSearchConfig.CreateDefault() with { GraphEnabled = true }
        };

        Assert.False(policy.QueryLogEnabled);
        Assert.True(policy.HybridSearch.GraphEnabled);
    }
}

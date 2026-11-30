using System.Text.Json;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Distribution.Contracts;
using Lari.AI.Distribution.Retrieval.Application;
using Lari.AI.Distribution.Retrieval.Tests.Infrastructure;
using Xunit;

namespace Lari.AI.Distribution.Retrieval.Tests;

/// <summary>
/// Phase 2.4: the control-plane <see cref="RetrievalControlPlaneQueryHandler"/>
/// — thin wrappers over the existing <c>IRagPolicyStore</c>/<c>IRagCatalogStore</c>.
/// </summary>
public sealed class RetrievalControlPlaneQueryHandlerTests
{
    private const string TenantId = "tenant-a";

    [Fact]
    public async Task ResolveRagPolicy_WithAValidPolicyId_ReturnsTheSerializedPolicy()
    {
        var policyStore = new FakeRagPolicyStore();
        var policy = RagPolicy.CreateDefault(TenantId, "Strict retrieval");
        policyStore.Seed(policy);
        var handler = new RetrievalControlPlaneQueryHandler(policyStore, new FakeRagCatalogStore());

        var response = await handler.HandleAsync(
            BuildRequest(RetrievalControlPlaneQueryHandler.ResolveRagPolicy, ("policyId", policy.Id.ToString())),
            TestContext.Current.CancellationToken);

        Assert.True(response.Success);
        var resolved = JsonSerializer.Deserialize<RagPolicy>(response.Payload.Span)!;
        Assert.Equal("Strict retrieval", resolved.Name);
    }

    [Fact]
    public async Task ResolveRagPolicy_MissingPolicyIdParameter_ReturnsAFailure()
    {
        var handler = new RetrievalControlPlaneQueryHandler(new FakeRagPolicyStore(), new FakeRagCatalogStore());

        var response = await handler.HandleAsync(
            BuildRequest(RetrievalControlPlaneQueryHandler.ResolveRagPolicy),
            TestContext.Current.CancellationToken);

        Assert.False(response.Success);
        Assert.Equal(DistributionErrorCode.InvalidRequest, response.ErrorCode);
    }

    [Fact]
    public async Task ResolveRagPolicy_UnknownPolicyId_ReturnsAFailure()
    {
        var handler = new RetrievalControlPlaneQueryHandler(new FakeRagPolicyStore(), new FakeRagCatalogStore());

        var response = await handler.HandleAsync(
            BuildRequest(RetrievalControlPlaneQueryHandler.ResolveRagPolicy, ("policyId", Guid.NewGuid().ToString())),
            TestContext.Current.CancellationToken);

        Assert.False(response.Success);
        Assert.Equal("policy-not-found", response.ErrorCode);
    }

    [Fact]
    public async Task ListEnabledCollections_ReturnsOnlyTheTenantsCollections()
    {
        var catalogStore = new FakeRagCatalogStore();
        catalogStore.SeedCollection(new RagCollectionRecord
        {
            Id = Guid.NewGuid(), TenantId = TenantId, Name = "docs", VectorStoreName = "qdrant",
        });
        catalogStore.SeedCollection(new RagCollectionRecord
        {
            Id = Guid.NewGuid(), TenantId = "other-tenant", Name = "other-docs", VectorStoreName = "qdrant",
        });
        var handler = new RetrievalControlPlaneQueryHandler(new FakeRagPolicyStore(), catalogStore);

        var response = await handler.HandleAsync(
            BuildRequest(RetrievalControlPlaneQueryHandler.ListEnabledCollections),
            TestContext.Current.CancellationToken);

        Assert.True(response.Success);
        var collections = JsonSerializer.Deserialize<List<RagCollectionRecord>>(response.Payload.Span)!;
        Assert.Single(collections);
        Assert.Equal("docs", collections[0].Name);
    }

    [Fact]
    public async Task HandleAsync_UnknownQueryName_ReturnsAFailure()
    {
        var handler = new RetrievalControlPlaneQueryHandler(new FakeRagPolicyStore(), new FakeRagCatalogStore());

        var response = await handler.HandleAsync(
            BuildRequest("delete-everything"), TestContext.Current.CancellationToken);

        Assert.False(response.Success);
        Assert.Equal(DistributionErrorCode.InvalidRequest, response.ErrorCode);
    }

    private static ControlPlaneQueryRequest BuildRequest(string queryName, params (string Key, string Value)[] parameters)
        => new(
            TenantId,
            "retrieval",
            "cluster-a",
            queryName,
            new TenantClaim(TenantId, "retrieval", queryName, "cluster-a", DateTimeOffset.UtcNow.AddSeconds(30), "nonce", "sig"),
            parameters.ToDictionary(p => p.Key, p => p.Value));
}

using System.Net;
using System.Net.Http.Json;
using Lari.Samples.ControlPlaneHost.Controllers;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace Lari.Samples.ControlPlaneHost.Tests;

/// <summary>
/// Phase 1.4/1.5 (the distribution contract): the
/// target-catalog listing (§7.1) and tenant-binding admin surface (§7.2),
/// exercised over a real HTTP host in the dedicated control-plane sample.
/// </summary>
public sealed class DistributionAdminControllerTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly HttpClient _client;

    public DistributionAdminControllerTests(WebApplicationFactory<Program> factory)
    {
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task ListTargets_ForRetrieval_ReturnsBothClusters_WithMaskedTokens()
    {
        var targets = await _client.GetFromJsonAsync<TargetResponse[]>(
            "/api/admin/distribution/targets/retrieval", TestContext.Current.CancellationToken);

        Assert.NotNull(targets);
        Assert.Equal(2, targets!.Length);
        Assert.All(targets, target => Assert.Equal("****", target.ServiceToken));
        Assert.Contains(targets, t => t.Name == "cluster-a" && t.IsDefault);
        Assert.Contains(targets, t => t.Name == "cluster-b" && !t.IsDefault);
    }

    [Fact]
    public async Task GetBinding_WithNoExplicitBinding_ReturnsTheDefaultTarget()
    {
        var binding = await _client.GetFromJsonAsync<BindingResponse>(
            "/api/admin/distribution/bindings/unbound-tenant/retrieval", TestContext.Current.CancellationToken);

        Assert.NotNull(binding);
        Assert.Equal("cluster-a", binding!.TargetName);
        Assert.False(binding.IsExplicit);
    }

    [Fact]
    public async Task UpdateBinding_WithAValidTargetName_PersistsAndReflectsOnGet()
    {
        var tenantId = $"tenant-{Guid.NewGuid():N}";

        var putResponse = await _client.PutAsJsonAsync(
            $"/api/admin/distribution/bindings/{tenantId}/retrieval",
            new UpdateBindingRequest("cluster-b"),
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, putResponse.StatusCode);

        var binding = await _client.GetFromJsonAsync<BindingResponse>(
            $"/api/admin/distribution/bindings/{tenantId}/retrieval", TestContext.Current.CancellationToken);

        Assert.NotNull(binding);
        Assert.Equal("cluster-b", binding!.TargetName);
        Assert.True(binding.IsExplicit);
    }

    [Fact]
    public async Task UpdateBinding_WithAnUnknownTargetName_ReturnsBadRequest_AndDoesNotPersist()
    {
        var tenantId = $"tenant-{Guid.NewGuid():N}";

        var putResponse = await _client.PutAsJsonAsync(
            $"/api/admin/distribution/bindings/{tenantId}/retrieval",
            new UpdateBindingRequest("cluster-does-not-exist"),
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, putResponse.StatusCode);

        var binding = await _client.GetFromJsonAsync<BindingResponse>(
            $"/api/admin/distribution/bindings/{tenantId}/retrieval", TestContext.Current.CancellationToken);

        Assert.NotNull(binding);
        Assert.False(binding!.IsExplicit); // still falls back to the default — nothing was persisted
    }

    [Fact]
    public async Task TwoTenants_CanBeBoundToDifferentTargets_Independently()
    {
        var tenantA = $"tenant-a-{Guid.NewGuid():N}";
        var tenantB = $"tenant-b-{Guid.NewGuid():N}";

        await _client.PutAsJsonAsync(
            $"/api/admin/distribution/bindings/{tenantA}/retrieval",
            new UpdateBindingRequest("cluster-a"),
            TestContext.Current.CancellationToken);
        await _client.PutAsJsonAsync(
            $"/api/admin/distribution/bindings/{tenantB}/retrieval",
            new UpdateBindingRequest("cluster-b"),
            TestContext.Current.CancellationToken);

        var bindingA = await _client.GetFromJsonAsync<BindingResponse>(
            $"/api/admin/distribution/bindings/{tenantA}/retrieval", TestContext.Current.CancellationToken);
        var bindingB = await _client.GetFromJsonAsync<BindingResponse>(
            $"/api/admin/distribution/bindings/{tenantB}/retrieval", TestContext.Current.CancellationToken);

        Assert.Equal("cluster-a", bindingA!.TargetName);
        Assert.Equal("cluster-b", bindingB!.TargetName);
    }
}

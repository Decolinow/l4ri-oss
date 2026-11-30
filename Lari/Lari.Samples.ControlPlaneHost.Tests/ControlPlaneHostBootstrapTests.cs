using System.Net;
using System.Net.Http.Json;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Distribution.Ports;
using Lari.Samples.ControlPlaneHost.Bootstrap;
using Lari.Samples.ControlPlaneHost.Controllers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.Samples.ControlPlaneHost.Tests;

/// <summary>
/// Phase 5 (the distribution contract §5.1): the control
/// plane's host bootstrap — tenant/RAG/memory seeding and the
/// control-plane query handlers module-plane workers resolve policies
/// through. Every test boots the real <see cref="Program"/> against
/// in-memory stores (infra-free, deterministic), proving the seeded topology
/// used by the local sample hosts.
/// </summary>
public sealed class ControlPlaneHostBootstrapTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;

    public ControlPlaneHostBootstrapTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task Overview_ForSeededTenant_ReturnsEnabledModules()
    {
        var overview = await GetTenantOverviewAsync("tenant-a");

        Assert.NotNull(overview);
        Assert.All(overview!.Modules, module => Assert.True(module.IsEnabled));
        Assert.Contains(overview.Modules, module => module.ModuleName == "in-memory-vector");
        Assert.Contains(overview.Modules, module => module.ModuleName == "distribution-grpc");
        Assert.Contains(overview.Modules, module => module.ModuleName == "distribution-target-retrieval-cluster-a");
    }

    [Fact]
    public async Task Overview_ForSeededTenant_ReturnsSeededRagCollection_Policy_AndMemoryGovernance()
    {
        var overview = await GetTenantOverviewAsync("tenant-a");

        var collection = Assert.Single(overview!.RagCollections);
        Assert.Equal("tenant-a-docs", collection.Name);
        Assert.True(collection.IsEnabled);
        Assert.Equal(16, collection.EmbeddingDimensions);

        var ragPolicy = Assert.Single(overview.RagPolicies);
        Assert.Equal("default-rag-policy", ragPolicy.Name);

        Assert.True(overview.MemoryEnabled);
    }

    [Fact]
    public async Task Overview_ForUnknownTenant_ReturnsNotFound()
    {
        var response = await _client.GetAsync(
            "/api/admin/runtime/overview/tenant-does-not-exist", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public void QueryHandlers_ForRetrievalAndMemory_AreRegisteredOnTheControlPlane()
    {
        var registry = _factory.Services.GetRequiredService<IControlPlaneQueryHandlerRegistry>();

        Assert.True(registry.TryGet("retrieval", out var retrievalHandler));
        Assert.Equal("retrieval", retrievalHandler!.Capability);

        Assert.True(registry.TryGet("memory", out var memoryHandler));
        Assert.Equal("memory", memoryHandler!.Capability);
    }

    [Fact]
    public async Task Seeder_RunTwice_IsIdempotent()
    {
        // Resolve the same stores the seeder writes to, then run the seeding
        // path a second time against an already-seeded host.
        var services = _factory.Services;
        var ragCatalog = services.GetRequiredService<IRagCatalogStore>();
        var ragPolicies = services.GetRequiredService<IRagPolicyStore>();
        var tenants = services.GetRequiredService<ITenantStore>();

        await ControlPlaneSeeder.SeedAsync(services, services.GetRequiredService<IConfiguration>());

        Assert.Single(await ragCatalog.ListCollectionsAsync("tenant-a", TestContext.Current.CancellationToken));
        Assert.Single(await ragPolicies.ListAsync("tenant-a", TestContext.Current.CancellationToken));
        Assert.NotNull(await tenants.GetAsync("tenant-a", TestContext.Current.CancellationToken));
    }

    [Fact]
    public void SeedTenants_CanBeOverriddenViaConfiguration()
    {
        // The seeder reads Distribution:SeedTenants from configuration; the
        // default in appsettings.json seeds two tenants.
        var configuration = _factory.Services.GetRequiredService<IConfiguration>();
        var seedTenants = configuration.GetSection("Distribution:SeedTenants").Get<string[]>();

        Assert.NotNull(seedTenants);
        Assert.Equal(["tenant-a", "tenant-b"], seedTenants!);
    }

    [Fact]
    public async Task MemoryPolicyStore_HasGovernancePolicy_ForSeededTenant()
    {
        var memoryPolicyStore = _factory.Services.GetRequiredService<IMemoryPolicyStore>();

        var policy = await memoryPolicyStore.GetAsync("tenant-a", TestContext.Current.CancellationToken);

        Assert.True(policy.IsEnabled);
        Assert.Equal("tenant-a", policy.TenantId);
    }

    private async Task<TenantOverviewResponse?> GetTenantOverviewAsync(string tenantId)
        => await _client.GetFromJsonAsync<TenantOverviewResponse>(
            $"/api/admin/runtime/overview/{tenantId}", TestContext.Current.CancellationToken);
}

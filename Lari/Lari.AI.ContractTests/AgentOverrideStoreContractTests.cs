using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Xunit;

namespace Lari.AI.ContractTests;

/// <summary>
/// Behavioral contract every <see cref="IAgentOverrideStore"/> adapter must satisfy: one override per tenant and host agent,
/// replace on upsert, a lossless round trip of the field values (JSON text), and tenant isolation. Each test uses fresh random
/// tenant and agent ids so adapters that share infrastructure across tests stay isolated.
/// </summary>
public abstract class AgentOverrideStoreContractTests : IAsyncLifetime
{
    private static readonly DateTimeOffset UpdatedAt = new(2026, 11, 25, 10, 30, 0, TimeSpan.Zero);

    private IAgentOverrideStore? _store;

    protected abstract Task<IAgentOverrideStore?> CreateStoreAsync();

    protected virtual ValueTask DisposeStoreAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _store = await CreateStoreAsync();

    public ValueTask DisposeAsync() => DisposeStoreAsync();

    [Fact]
    public async Task GetAsync_WhenNoOverride_ReturnsNull()
    {
        var store = RequireStore();

        Assert.Null(await store.GetAsync(NewTenant(), Guid.NewGuid(), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task UpsertAsync_ThenGetAsync_RoundTripsEveryFieldAndTheJsonValuesExactly()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var agentId = Guid.NewGuid();
        var fields = new Dictionary<string, string>
        {
            ["systemPrompt"] = "\"Line one.\\nLine \\\"two\\\" with unicode \\u00e9.\"",
            ["temperature"] = "0.3",
            ["tags"] = "[\"built-in\",\"mine\"]",
            ["responseSchema"] = "null"
        };

        await store.UpsertAsync(new AgentOverride(tenant, agentId, fields, 3, UpdatedAt, "admin"), TestContext.Current.CancellationToken);
        var loaded = await store.GetAsync(tenant, agentId, TestContext.Current.CancellationToken);

        Assert.NotNull(loaded);
        Assert.Equal(tenant, loaded.TenantId);
        Assert.Equal(agentId, loaded.AgentId);
        Assert.Equal(3, loaded.Revision);
        Assert.Equal(UpdatedAt, loaded.UpdatedAt);
        Assert.Equal("admin", loaded.UpdatedBy);
        Assert.Equal(fields.OrderBy(pair => pair.Key), loaded.Fields.OrderBy(pair => pair.Key));
    }

    [Fact]
    public async Task UpsertAsync_ForTheSameTenantAndAgent_ReplacesTheWholePatch()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var agentId = Guid.NewGuid();
        await store.UpsertAsync(
            new AgentOverride(tenant, agentId, new Dictionary<string, string> { ["description"] = "\"a\"", ["modelId"] = "\"m\"" }, 1, UpdatedAt, "first"),
            TestContext.Current.CancellationToken);
        await store.UpsertAsync(
            new AgentOverride(tenant, agentId, new Dictionary<string, string> { ["description"] = "\"b\"" }, 2, UpdatedAt.AddHours(1), "second"),
            TestContext.Current.CancellationToken);

        var loaded = await store.GetAsync(tenant, agentId, TestContext.Current.CancellationToken);
        var listed = await store.ListAsync(tenant, TestContext.Current.CancellationToken);

        Assert.Equal(["description"], loaded!.Fields.Keys);
        Assert.Equal("\"b\"", loaded.Fields["description"]);
        Assert.Equal(2, loaded.Revision);
        Assert.Equal("second", loaded.UpdatedBy);
        Assert.Single(listed);
    }

    [Fact]
    public async Task ListAsync_ReturnsOnlyTheTenantsOverrides()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await store.UpsertAsync(Override(tenant, first), TestContext.Current.CancellationToken);
        await store.UpsertAsync(Override(tenant, second), TestContext.Current.CancellationToken);
        await store.UpsertAsync(Override(NewTenant(), Guid.NewGuid()), TestContext.Current.CancellationToken);

        var listed = await store.ListAsync(tenant, TestContext.Current.CancellationToken);

        Assert.Equal(new[] { first, second }.Order(), listed.Select(value => value.AgentId).Order());
        Assert.All(listed, value => Assert.Equal(tenant, value.TenantId));
    }

    [Fact]
    public async Task DeleteAsync_ReturnsTrueOnceThenFalse()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var agentId = Guid.NewGuid();
        await store.UpsertAsync(Override(tenant, agentId), TestContext.Current.CancellationToken);

        Assert.True(await store.DeleteAsync(tenant, agentId, TestContext.Current.CancellationToken));
        Assert.False(await store.DeleteAsync(tenant, agentId, TestContext.Current.CancellationToken));
        Assert.Null(await store.GetAsync(tenant, agentId, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TenantKeys_AreCaseInsensitiveAndTrimmed()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var agentId = Guid.NewGuid();
        await store.UpsertAsync(Override(tenant, agentId), TestContext.Current.CancellationToken);
        var variant = $"  {tenant.ToUpperInvariant()} ";

        Assert.NotNull(await store.GetAsync(variant, agentId, TestContext.Current.CancellationToken));
        Assert.Single(await store.ListAsync(variant, TestContext.Current.CancellationToken));
        Assert.True(await store.DeleteAsync(variant, agentId, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task OtherTenant_NeverSeesChangesOrDeletesTheOverride()
    {
        var store = RequireStore();
        var tenantA = NewTenant();
        var tenantB = NewTenant();
        var agentId = Guid.NewGuid();
        await store.UpsertAsync(Override(tenantA, agentId), TestContext.Current.CancellationToken);

        Assert.Null(await store.GetAsync(tenantB, agentId, TestContext.Current.CancellationToken));
        Assert.Empty(await store.ListAsync(tenantB, TestContext.Current.CancellationToken));
        Assert.False(await store.DeleteAsync(tenantB, agentId, TestContext.Current.CancellationToken));
        Assert.NotNull(await store.GetAsync(tenantA, agentId, TestContext.Current.CancellationToken));
    }

    private static AgentOverride Override(string tenant, Guid agentId)
        => new(tenant, agentId, new Dictionary<string, string> { ["description"] = "\"x\"" }, 1, UpdatedAt, "u");

    private static string NewTenant() => $"tenant-agent-override-{Guid.NewGuid():N}";

    private IAgentOverrideStore RequireStore()
    {
        if (_store is null)
        {
            Assert.Skip("This adapter's backing infrastructure is not reachable.");
        }

        return _store;
    }
}

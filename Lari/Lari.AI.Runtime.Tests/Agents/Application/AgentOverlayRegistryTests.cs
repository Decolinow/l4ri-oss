using Lari.AI.Core.Agents.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Application;

public sealed class AgentOverlayRegistryTests
{
    private readonly InMemoryAgentRegistry _inner = new();
    private readonly InMemoryAgentOverrideStore _store = new();
    private readonly AgentOverlayRegistry _registry;
    private readonly AgentDefinition _host = AgentDefinitions.CreateDefault("Shared", "Host agent", systemPrompt: "Host prompt.");

    public AgentOverlayRegistryTests()
    {
        _registry = new AgentOverlayRegistry(_inner, _store);
        _inner.Register(_host);
    }

    private ValueTask CustomizeAsync(string tenant, string prompt, int revision = 1)
        => _store.UpsertAsync(
            new AgentOverride(tenant, _host.Id.Value, new Dictionary<string, string> { ["systemPrompt"] = $"\"{prompt}\"" }, revision, DateTimeOffset.UtcNow, "admin"));

    [Fact]
    public async Task AnUncustomizedHostAgent_IsReturnedAsTheHostDefines()
    {
        var found = await _registry.GetAsync(_host.Id, "t1", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("Host prompt.", found!.SystemPrompt);
        Assert.Equal(_host.VersionId, found.VersionId);
    }

    [Fact]
    public async Task ACustomizedHostAgent_IsMergedForGetAndListOfThatTenantOnly()
    {
        await CustomizeAsync("t1", "Tenant one.");
        var ct = TestContext.Current.CancellationToken;

        var mine = await _registry.GetAsync(_host.Id, "t1", cancellationToken: ct);
        var theirs = await _registry.GetAsync(_host.Id, "t2", cancellationToken: ct);
        var listed = Assert.Single(await _registry.ListAsync("t1", ct));
        var otherListed = Assert.Single(await _registry.ListAsync("t2", ct));
        var system = await _registry.GetAsync(_host.Id, string.Empty, cancellationToken: ct);

        Assert.Equal("Tenant one.", mine!.SystemPrompt);
        Assert.Equal("Tenant one.", listed.SystemPrompt);
        Assert.Equal("Host prompt.", theirs!.SystemPrompt);
        Assert.Equal("Host prompt.", otherListed.SystemPrompt);
        Assert.Equal("Host prompt.", system!.SystemPrompt);
        Assert.NotEqual(_host.VersionId, mine.VersionId);
    }

    [Fact]
    public async Task AReadAfterTheOverrideIsRemoved_ReturnsTheHostAgentAgain_WithoutAnyCacheToInvalidate()
    {
        await CustomizeAsync("t1", "Tenant one.");
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal("Tenant one.", (await _registry.GetAsync(_host.Id, "t1", cancellationToken: ct))!.SystemPrompt);

        await _store.DeleteAsync("t1", _host.Id.Value, ct);

        Assert.Equal("Host prompt.", (await _registry.GetAsync(_host.Id, "t1", cancellationToken: ct))!.SystemPrompt);
    }

    [Fact]
    public async Task ARunsRecordedVersion_ResolvesAfterALaterEditOrReset()
    {
        await CustomizeAsync("t1", "One.", revision: 1);
        var ct = TestContext.Current.CancellationToken;
        var recorded = (await _registry.GetAsync(_host.Id, "t1", cancellationToken: ct))!.VersionId;

        await CustomizeAsync("t1", "Two.", revision: 2);
        var afterEdit = await _registry.GetAsync(_host.Id, "t1", recorded, ct);
        await _store.DeleteAsync("t1", _host.Id.Value, ct);
        var afterReset = await _registry.GetAsync(_host.Id, "t1", recorded, ct);

        Assert.Equal("Two.", afterEdit!.SystemPrompt);
        Assert.Equal("Host prompt.", afterReset!.SystemPrompt);
        // The version the host stored is returned exactly, customized or not.
        await CustomizeAsync("t1", "Three.", revision: 3);
        Assert.Equal("Host prompt.", (await _registry.GetAsync(_host.Id, "t1", _host.VersionId, ct))!.SystemPrompt);
    }

    [Fact]
    public async Task AnUnknownVersionOfAnAgentThatDoesNotExist_StaysNull()
    {
        Assert.Null(await _registry.GetAsync(AgentId.Create(), "t1", AgentVersionId.Create(), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ATenantAgent_IsNeverMerged_AndHostAccessReturnsTheRawDefinition()
    {
        var own = AgentDefinitions.CreateDefault("Own", "Tenant agent", systemPrompt: "Mine.", tenantId: "t1");
        _inner.Register(own);
        await _store.UpsertAsync(
            new AgentOverride("t1", own.Id.Value, new Dictionary<string, string> { ["systemPrompt"] = "\"Hijacked\"" }, 1, DateTimeOffset.UtcNow, "admin"),
            TestContext.Current.CancellationToken);
        await CustomizeAsync("t1", "Tenant one.");
        var ct = TestContext.Current.CancellationToken;

        Assert.Equal("Mine.", (await _registry.GetAsync(own.Id, "t1", cancellationToken: ct))!.SystemPrompt);
        Assert.Null(await _registry.GetHostAsync(own.Id, "t1", ct));
        Assert.Equal("Host prompt.", (await _registry.GetHostAsync(_host.Id, "t1", ct))!.SystemPrompt);
        Assert.Contains(await _registry.ListHostAsync("t1", ct), agent => agent.SystemPrompt == "Host prompt.");
    }

    [Fact]
    public async Task RegisterAndDelete_PassThroughToTheInnerRegistry()
    {
        var own = AgentDefinitions.CreateDefault("Own", "Tenant agent", tenantId: "t1");
        var ct = TestContext.Current.CancellationToken;

        await _registry.RegisterAsync(own, ct);
        Assert.NotNull(await _inner.GetAsync(own.Id, "t1", cancellationToken: ct));
        Assert.True(await _registry.DeleteAsync(own.Id, "t1", ct));
        Assert.False(await _registry.DeleteAsync(_host.Id, "t1", ct));
    }
}

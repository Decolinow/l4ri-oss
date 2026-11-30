using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Distribution.Contracts;
using Lari.AI.Distribution.Memory.Application;
using Lari.AI.Distribution.Memory.Tests.Infrastructure;
using Xunit;

namespace Lari.AI.Distribution.Memory.Tests;

/// <summary>
/// Phase 3.4: the control-plane <see cref="MemoryControlPlaneQueryHandler"/>
/// — thin wrappers over the existing <c>IMemoryPolicyStore</c>.
/// </summary>
public sealed class MemoryControlPlaneQueryHandlerTests
{
    private const string TenantId = "tenant-a";

    [Fact]
    public async Task ResolveMemoryPolicy_WithoutAnAgentId_ReturnsTheTenantWidePolicy()
    {
        var policyStore = new FakeMemoryPolicyStore();
        policyStore.Seed(MemoryGovernancePolicy.CreateDefault(TenantId));
        var handler = new MemoryControlPlaneQueryHandler(policyStore);

        var response = await handler.HandleAsync(
            BuildRequest(MemoryControlPlaneQueryHandler.ResolveMemoryPolicy),
            TestContext.Current.CancellationToken);

        Assert.True(response.Success);
        var resolved = JsonSerializer.Deserialize<MemoryGovernancePolicy>(response.Payload.Span)!;
        Assert.Equal(TenantId, resolved.TenantId);
        Assert.True(resolved.IsEnabled);
    }

    [Fact]
    public async Task ResolveMemoryPolicy_WithAnAgentId_ReturnsTheAgentSpecificPolicy()
    {
        var policyStore = new FakeMemoryPolicyStore();
        var agentId = new AgentId(Guid.NewGuid());
        policyStore.Seed(new MemoryGovernancePolicy(
            TenantId, agentId, IsEnabled: false, TimeSpan.FromDays(30), DateTimeOffset.UtcNow, "test"));
        var handler = new MemoryControlPlaneQueryHandler(policyStore);

        var response = await handler.HandleAsync(
            BuildRequest(MemoryControlPlaneQueryHandler.ResolveMemoryPolicy, ("agentId", agentId.Value.ToString())),
            TestContext.Current.CancellationToken);

        Assert.True(response.Success);
        var resolved = JsonSerializer.Deserialize<MemoryGovernancePolicy>(response.Payload.Span)!;
        Assert.Equal(agentId.Value, resolved.AgentId!.Value);
        Assert.False(resolved.IsEnabled);
    }

    [Fact]
    public async Task HandleAsync_UnknownQueryName_ReturnsAFailure()
    {
        var handler = new MemoryControlPlaneQueryHandler(new FakeMemoryPolicyStore());

        var response = await handler.HandleAsync(
            BuildRequest("delete-everything"), TestContext.Current.CancellationToken);

        Assert.False(response.Success);
        Assert.Equal(DistributionErrorCode.InvalidRequest, response.ErrorCode);
    }

    private static ControlPlaneQueryRequest BuildRequest(string queryName, params (string Key, string Value)[] parameters)
        => new(
            TenantId,
            "memory",
            "cluster-a",
            queryName,
            new TenantClaim(TenantId, "memory", queryName, "cluster-a", DateTimeOffset.UtcNow.AddSeconds(30), "nonce", "sig"),
            parameters.ToDictionary(p => p.Key, p => p.Value));
}

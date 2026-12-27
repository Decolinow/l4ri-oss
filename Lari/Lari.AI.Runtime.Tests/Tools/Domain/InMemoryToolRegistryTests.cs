using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Tools.Domain;

public sealed class InMemoryToolRegistryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RegisteringTheSameNameFromAnotherType_Throws()
    {
        var registry = new InMemoryToolRegistry();
        await registry.RegisterAsync(new FirstDuplicate(), cancellationToken: Ct);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await registry.RegisterAsync(new SecondDuplicate(), cancellationToken: Ct));

        Assert.Contains("dup", exception.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(FirstDuplicate), exception.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(SecondDuplicate), exception.Message, StringComparison.Ordinal);
        var descriptor = await registry.GetDescriptorAsync("dup", Ct);
        Assert.Equal(ToolRisk.ReadOnly, descriptor!.Risk);
    }

    [Fact]
    public async Task PerToolPolicyOnTheAttribute_ReachesTheDescriptor()
    {
        var registry = new InMemoryToolRegistry();
        await registry.RegisterAsync(new PolicyTool(), cancellationToken: Ct);

        var descriptor = await registry.GetDescriptorAsync("policy_tool", Ct);

        Assert.Equal(2, descriptor!.MaxConcurrency);
        Assert.Equal(30, descriptor.MaxCallsPerMinute);
        Assert.Equal(1000, descriptor.MaxOutputLines);
        Assert.Equal(8000, descriptor.MaxOutputCharacters);
    }

    [Fact]
    public async Task AnAttributeWithoutPolicy_LeavesTheDescriptorLimitsUnset()
    {
        var registry = new InMemoryToolRegistry();
        await registry.RegisterAsync(new FirstDuplicate(), cancellationToken: Ct);

        var descriptor = await registry.GetDescriptorAsync("dup", Ct);

        Assert.Null(descriptor!.MaxConcurrency);
        Assert.Null(descriptor.MaxCallsPerMinute);
        Assert.Null(descriptor.MaxOutputLines);
        Assert.Null(descriptor.MaxOutputCharacters);
    }

    [Fact]
    public async Task PollingOnTheAttribute_ReachesTheDescriptor_AndIsOffByDefault()
    {
        var registry = new InMemoryToolRegistry();
        await registry.RegisterAsync(new PollingTool(), cancellationToken: Ct);
        await registry.RegisterAsync(new FirstDuplicate(), cancellationToken: Ct);

        Assert.True((await registry.GetDescriptorAsync("job_status", Ct))!.IsPolling);
        Assert.False((await registry.GetDescriptorAsync("dup", Ct))!.IsPolling);
    }

    [Fact]
    public async Task HideApprovalArgumentsOnTheAttribute_ReachesTheDescriptor_AndIsOffByDefault()
    {
        var registry = new InMemoryToolRegistry();
        await registry.RegisterAsync(new HiddenArgumentsTool(), cancellationToken: Ct);
        await registry.RegisterAsync(new FirstDuplicate(), cancellationToken: Ct);

        Assert.True((await registry.GetDescriptorAsync("store_credential", Ct))!.HideApprovalArguments);
        Assert.False((await registry.GetDescriptorAsync("dup", Ct))!.HideApprovalArguments);
    }

    private sealed class HiddenArgumentsTool
    {
        [LariTool("store_credential", HideApprovalArguments = true)]
        public string Run() => "ok";
    }

    private sealed class PollingTool
    {
        [LariTool("job_status", Polling = true)]
        public string Run() => "running";
    }

    private sealed class PolicyTool
    {
        [LariTool("policy_tool", MaxConcurrency = 2, MaxCallsPerMinute = 30, MaxOutputLines = 1000, MaxOutputCharacters = 8000)]
        public string Run() => "ok";
    }

    [Fact]
    public async Task NameComparisonIgnoresCase()
    {
        var registry = new InMemoryToolRegistry();
        await registry.RegisterAsync(new FirstDuplicate(), cancellationToken: Ct);

        await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await registry.RegisterAsync(new UpperCaseDuplicate(), cancellationToken: Ct));
    }

    [Fact]
    public async Task RegisteringTheSameInstanceTwice_IsIdempotent()
    {
        var registry = new InMemoryToolRegistry();
        var instance = new FirstDuplicate();

        await registry.RegisterAsync(instance, cancellationToken: Ct);
        await registry.RegisterAsync(new FirstDuplicate(), cancellationToken: Ct);

        Assert.Single(await registry.ListAsync(ToolQuery.All, Ct));
    }

    [Fact]
    public async Task AFailedRegistration_LeavesNothingOfTheTypeRegistered()
    {
        var registry = new InMemoryToolRegistry();
        await registry.RegisterAsync(new FirstDuplicate(), cancellationToken: Ct);

        await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await registry.RegisterAsync(new HalfDuplicate(), cancellationToken: Ct));

        Assert.Null(await registry.GetDescriptorAsync("unique_before", Ct));
        Assert.Null(await registry.GetDescriptorAsync("unique_after", Ct));
    }

    [Fact]
    public async Task MethodsWithoutAnAttribute_AreNotRegistered()
    {
        var registry = new InMemoryToolRegistry();
        await registry.RegisterAsync(new MixedTool(), cancellationToken: Ct);

        var names = (await registry.ListAsync(ToolQuery.All, Ct)).Select(tool => tool.Name).ToArray();

        Assert.Equal(["a", "b"], names.Order().ToArray());
    }

    [Fact]
    public async Task ToolNameAttributeAlone_IsEnough()
    {
        var registry = new InMemoryToolRegistry();
        await registry.RegisterAsync(new MixedTool(), cancellationToken: Ct);

        Assert.NotNull(await registry.GetDescriptorAsync("b", Ct));
    }

    [Fact]
    public async Task LegacyMode_RegistersEverythingAndReportsIt()
    {
        var registry = new InMemoryToolRegistry(discovery: ToolDiscoveryMode.Legacy);
        await registry.RegisterAsync(new MixedTool(), cancellationToken: Ct);

        var names = (await registry.ListAsync(ToolQuery.All, Ct)).Select(tool => tool.Name).Order().ToArray();

        Assert.Equal(["Helper", "a", "b"], names.Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(["MixedTool.Helper"], registry.LegacyRegistrations);
    }

    public sealed class MixedTool
    {
        [LariTool("a")]
        public string A() => "a";

        [ToolName("b")]
        public string B() => "b";

        public string Helper() => "helper";
    }

    public sealed class FirstDuplicate
    {
        [LariTool("dup", Risk = ToolRisk.ReadOnly)]
        public string Run() => "first";
    }

    public sealed class SecondDuplicate
    {
        [LariTool("dup", Risk = ToolRisk.Privileged)]
        public string Run() => "second";
    }

    public sealed class UpperCaseDuplicate
    {
        [LariTool("DUP")]
        public string Run() => "upper";
    }

    public sealed class HalfDuplicate
    {
        [LariTool("unique_before")]
        public string Before() => "a";

        [LariTool("dup")]
        public string Clash() => "b";

        [LariTool("unique_after")]
        public string After() => "c";
    }
}

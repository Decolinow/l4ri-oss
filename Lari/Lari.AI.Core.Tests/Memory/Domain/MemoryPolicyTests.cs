using Lari.AI.Core.Memory.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Memory.Domain;

public class MemoryPolicyTests
{
    [Fact]
    public void CreateDefault_GeneratesFreshIdAndAppliesDefaults()
    {
        var first = MemoryPolicy.CreateDefault("tenant-1", "Balanced");
        var second = MemoryPolicy.CreateDefault("tenant-1", "Balanced");

        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal("tenant-1", first.TenantId);
        Assert.Equal("Balanced", first.Name);
        Assert.Equal(string.Empty, first.Description);
        Assert.NotNull(first.Config);
        Assert.Equal([MemoryTierKind.FullText], first.Config.ActiveTiers);
        Assert.Equal("system", first.UpdatedBy);
    }

    [Fact]
    public void With_OverridesConfig()
    {
        var policy = MemoryPolicy.CreateDefault("tenant-1", "Policy")
            with
        {
            Config = MemoryConfig.CreateDefault() with { AutoInjectIntoContext = true }
        };

        Assert.True(policy.Config.AutoInjectIntoContext);
    }
}

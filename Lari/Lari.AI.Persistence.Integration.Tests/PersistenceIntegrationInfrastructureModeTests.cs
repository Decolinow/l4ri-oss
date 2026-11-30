using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

public sealed class PersistenceIntegrationInfrastructureModeTests
{
    [Fact]
    public void Parse_WhenUnset_UsesSafeAutoMode()
    {
        var mode = PersistenceIntegrationInfrastructureMode.Parse(null);

        Assert.True(mode.UsesExternal);
        Assert.True(mode.UsesContainers);
        Assert.True(mode.RequiresAvailableServices);
    }

    [Fact]
    public void Parse_WhenExternal_DisablesContainerProvisioning()
    {
        var mode = PersistenceIntegrationInfrastructureMode.Parse(" external ");

        Assert.True(mode.UsesExternal);
        Assert.False(mode.UsesContainers);
        Assert.False(mode.RequiresAvailableServices);
    }

    [Fact]
    public void Parse_WhenTestcontainers_RequiresManagedServices()
    {
        var mode = PersistenceIntegrationInfrastructureMode.Parse("TESTCONTAINERS");

        Assert.False(mode.UsesExternal);
        Assert.True(mode.UsesContainers);
        Assert.True(mode.RequiresAvailableServices);
    }

    [Fact]
    public void Parse_WhenUnknown_ReportsAllowedModes()
    {
        var error = Assert.Throws<InvalidOperationException>(
            () => PersistenceIntegrationInfrastructureMode.Parse("local"));

        Assert.Contains("auto", error.Message);
        Assert.Contains("external", error.Message);
        Assert.Contains("testcontainers", error.Message);
    }
}

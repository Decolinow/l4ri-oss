using DotNet.Testcontainers.Builders;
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

    [Theory]
    [InlineData(null, true)]
    [InlineData("external", false)]
    [InlineData("testcontainers", false)]
    public async Task Provisioning_WhenDockerIsMissing_IsToleratedOnlyInAutoMode(string? value, bool tolerated)
    {
        var mode = PersistenceIntegrationInfrastructureMode.Parse(value);
        var missingDocker = new DockerUnavailableException("The Docker endpoint was not found.");

        var reports = 0;

        var error = await Record.ExceptionAsync(() =>
            PersistenceIntegrationInfrastructureFixture.ConfigureUnlessDockerIsMissingAsync(
                mode, () => Task.FromException(missingDocker), () => reports++));

        Assert.Equal(tolerated, error is null);
        Assert.Equal(tolerated ? 1 : 0, reports);
    }

    [Fact]
    public async Task Provisioning_WhenTheContainerFailsForAnotherReason_Fails()
    {
        var mode = PersistenceIntegrationInfrastructureMode.Parse(null);

        await Assert.ThrowsAsync<TimeoutException>(() =>
            PersistenceIntegrationInfrastructureFixture.ConfigureUnlessDockerIsMissingAsync(
                mode, () => Task.FromException(new TimeoutException()), () => Assert.Fail("Docker was not missing.")));
    }

    [Theory]
    [InlineData(true, "Docker is not available")]
    [InlineData(false, "not configured")]
    public void MissingServiceReason_NamesTheServiceTheVariableAndTheCause(bool dockerUnavailable, string cause)
    {
        var reason = IntegrationInfrastructure.DescribeMissingService("Redis", "LARI_TEST_REDIS", dockerUnavailable);

        Assert.Contains("Redis", reason);
        Assert.Contains(cause, reason);
        Assert.Contains("LARI_TEST_REDIS", reason);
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

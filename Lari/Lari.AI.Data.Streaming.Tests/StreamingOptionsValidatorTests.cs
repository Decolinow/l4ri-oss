using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Data.Streaming.Tests;

public sealed class StreamingOptionsValidatorTests
{
    private static ValidateOptionsResult Validate(SinkRouteOptions route)
        => new StreamingOptionsValidator().Validate(null, new StreamingOptions { Routes = [route] });

    private static SinkRouteOptions Route(params (string Key, string Value)[] filters) => new()
    {
        SinkName = "audit-sink",
        MetadataFilters = filters.ToDictionary(filter => filter.Key, filter => filter.Value)
    };

    [Theory]
    [InlineData("TenantId")]
    [InlineData("tenantid")]
    [InlineData("AgentName")]
    [InlineData("SessionId")]
    [InlineData("RunId")]
    [InlineData("RootRunId")]
    [InlineData("ParentRunId")]
    [InlineData("SourceRunId")]
    public void Validate_AcceptsEverySupportedKey(string key)
    {
        Assert.True(Validate(Route((key, "value"))).Succeeded);
    }

    [Fact]
    public void Validate_AcceptsARouteWithoutFilters()
    {
        Assert.True(Validate(Route()).Succeeded);
    }

    [Fact]
    public void Validate_RejectsAnUnknownKeyNamingTheRouteAndTheKey()
    {
        var result = Validate(Route(("Colour", "secret-value")));

        Assert.True(result.Failed);
        Assert.Contains("audit-sink", result.FailureMessage);
        Assert.Contains("Colour", result.FailureMessage);
        Assert.DoesNotContain("secret-value", result.FailureMessage);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a,,b")]
    public void Validate_RejectsAnEmptyValueOrListEntry(string value)
    {
        var result = Validate(Route(("TenantId", value)));

        Assert.True(result.Failed);
        Assert.Contains("audit-sink", result.FailureMessage);
        Assert.Contains("TenantId", result.FailureMessage);
    }

    [Fact]
    public void Validate_RejectsKeysThatDifferOnlyInCase()
    {
        var result = Validate(Route(("TenantId", "a"), ("tenantid", "b")));

        Assert.True(result.Failed);
        Assert.Contains("more than once", result.FailureMessage);
    }

    [Fact]
    public void AddLariEventStreaming_RegistersTheValidatorForStartupValidation()
    {
        var services = new ServiceCollection();

        services.AddLariEventStreaming();

        var descriptor = Assert.Single(
            services,
            item => item.ServiceType == typeof(IValidateOptions<StreamingOptions>));
        Assert.Equal(typeof(StreamingOptionsValidator), descriptor.ImplementationType);
        Assert.Contains(services, item => item.ServiceType == typeof(IStartupValidator));
    }

    [Fact]
    public void AddLariEventStreaming_CalledTwice_RegistersOneValidator()
    {
        var services = new ServiceCollection();
        services.AddLariEventStreaming();
        services.AddLariEventStreaming();

        Assert.Single(
            services,
            descriptor => descriptor.ServiceType == typeof(IValidateOptions<StreamingOptions>));
    }
}

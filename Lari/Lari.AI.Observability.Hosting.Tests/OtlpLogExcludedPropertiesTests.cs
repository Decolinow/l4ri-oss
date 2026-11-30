using Xunit;

namespace Lari.AI.Observability.Hosting.Tests;

public class OtlpLogExcludedPropertiesTests
{
    private static LariObservabilityOptions Read(params (string Key, string? Value)[] entries) =>
        LariObservabilityOptions.FromConfiguration(LariObservabilityOptionsTests.Config(entries), "Production");

    private const string Key = "Lari:Observability:Otlp:Logs:ExcludedProperties";

    [Fact]
    public void Default_IsRequestNoiseAndTheResourceFields()
    {
        Assert.Equal(["RequestId", "ConnectionId", "service.version", "deployment.environment"], Read().OtlpLogExcludedProperties);
    }

    [Fact]
    public void CommaSeparatedValue_ReplacesTheDefault()
    {
        Assert.Equal(["RequestPath", "UserAgent"], Read((Key, " RequestPath , UserAgent ,")).OtlpLogExcludedProperties);
    }

    [Fact]
    public void ArrayValue_ReplacesTheDefault()
    {
        var options = Read((Key + ":0", "RequestId"), (Key + ":1", "ActionId"));

        Assert.Equal(["RequestId", "ActionId"], options.OtlpLogExcludedProperties);
    }

    [Fact]
    public void EmptyValue_ExportsEveryProperty()
    {
        Assert.Empty(Read((Key, "")).OtlpLogExcludedProperties);
    }
}

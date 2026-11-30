using Lari.AI.Observability.OpenTelemetry;
using Xunit;

namespace Lari.AI.Observability.Hosting.Tests;

public class MetricsOptionsTests
{
    private static LariObservabilityOptions Read(params (string Key, string? Value)[] entries) =>
        LariObservabilityOptions.FromConfiguration(LariObservabilityOptionsTests.Config(entries), "Production");

    [Fact]
    public void Defaults_AreScrapeWithExemplars()
    {
        var options = Read();

        Assert.Equal(LariMetricsMode.Scrape, options.MetricsMode);
        Assert.True(options.MetricsExemplars);
        Assert.False(options.ScrapeEndpointEnabled);
    }

    [Theory]
    [InlineData("scrape", LariMetricsMode.Scrape)]
    [InlineData("OTLP", LariMetricsMode.Otlp)]
    public void Mode_IsParsedCaseInsensitively(string raw, LariMetricsMode expected)
    {
        Assert.Equal(expected, Read(("Lari:Observability:Metrics:Mode", raw)).MetricsMode);
    }

    [Fact]
    public void Mode_RejectsUnknownValuesNamingTheKey()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Read(("Lari:Observability:Metrics:Mode", "push")));

        Assert.Contains("Lari:Observability:Metrics:Mode", ex.Message);
        Assert.DoesNotContain("push", ex.Message);
    }

    [Fact]
    public void OtlpMode_WithADeclaredScrapeEndpoint_IsRejectedBecauseMetricsHaveOnePath()
    {
        var options = Read(("Lari:Observability:Metrics:Mode", "otlp"));
        options.ScrapeEndpointEnabled = true;

        var ex = Assert.Throws<InvalidOperationException>(options.Validate);

        Assert.Contains("one path", ex.Message);
    }

    [Fact]
    public void Exemplars_CanBeDisabled()
    {
        Assert.False(Read(("Lari:Observability:Metrics:Exemplars", "false")).MetricsExemplars);
    }

    [Fact]
    public void UnprefixedObservabilityKeys_AreNotRead()
    {
        var options = Read(
            ("Observability:Otlp:Endpoint", "http://alloy:4317"),
            ("Observability:Metrics:Enabled", "true"));

        Assert.Null(options.OtlpEndpoint);
        Assert.False(options.ScrapeEndpointEnabled);
    }
}

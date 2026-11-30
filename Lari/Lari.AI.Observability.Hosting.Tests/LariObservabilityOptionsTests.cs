using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Observability.Hosting.Tests;

public class LariObservabilityOptionsTests
{
    internal static IConfiguration Config(params (string Key, string? Value)[] entries) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(entries.Select(e => new KeyValuePair<string, string?>(e.Key, e.Value)))
            .Build();

    [Fact]
    public void Defaults_AreEnabledWithNoPathConfigured()
    {
        var options = LariObservabilityOptions.FromConfiguration(Config(), "Production");

        Assert.True(options.Enabled);
        Assert.Equal("Production", options.Environment);
        Assert.Null(options.OtlpEndpoint);
        Assert.Null(options.LokiUrl);
        Assert.Equal("grpc", options.OtlpProtocol);
        Assert.Equal(1.0, options.TracesSamplingRatio);
        Assert.False(options.OtlpConfigured);
        Assert.False(options.LokiConfigured);
    }

    [Fact]
    public void Binds_AllKeys()
    {
        var options = LariObservabilityOptions.FromConfiguration(
            Config(
                ("Lari:Observability:Enabled", "true"),
                ("Lari:Observability:Environment", "staging"),
                ("Lari:Observability:Otlp:Endpoint", "http://alloy:4317"),
                ("Lari:Observability:Otlp:Protocol", "HTTP/Protobuf"),
                ("Lari:Observability:Otlp:Logs:Enabled", "false"),
                ("Lari:Observability:Traces:SamplingRatio", "0.25"),
                ("Logging:Loki:Enabled", "true"),
                ("Logging:Loki:Url", "http://loki:3100")),
            "Production");

        Assert.Equal("staging", options.Environment);
        Assert.Equal(new Uri("http://alloy:4317"), options.OtlpEndpoint);
        Assert.Equal("http/protobuf", options.OtlpProtocol);
        Assert.False(options.OtlpLogsEnabled);
        Assert.False(options.OtlpConfigured);
        Assert.Equal(0.25, options.TracesSamplingRatio);
        Assert.True(options.LokiConfigured);
    }

    [Fact]
    public void OtlpEndpoint_FallsBackToTheExistingOpenTelemetryKey()
    {
        var options = LariObservabilityOptions.FromConfiguration(
            Config(("OpenTelemetry:Exporter:Otlp:Endpoint", "http://collector:4317")));

        Assert.Equal(new Uri("http://collector:4317"), options.OtlpEndpoint);
    }

    [Fact]
    public void OtlpEndpoint_ExplicitKeyWinsOverFallback()
    {
        var options = LariObservabilityOptions.FromConfiguration(Config(
            ("Lari:Observability:Otlp:Endpoint", "http://alloy:4317"),
            ("OpenTelemetry:Exporter:Otlp:Endpoint", "http://collector:4317")));

        Assert.Equal(new Uri("http://alloy:4317"), options.OtlpEndpoint);
    }

    [Fact]
    public void OtlpEndpoint_LegacyKeyIgnoredWhenLegacyExportersAreDisabled()
    {
        var options = LariObservabilityOptions.FromConfiguration(Config(
            ("OpenTelemetry:Exporter:Otlp:Enabled", "false"),
            ("OpenTelemetry:Exporter:Otlp:Endpoint", "http://collector:4317")));

        Assert.Null(options.OtlpEndpoint);
    }

    [Fact]
    public void LokiWithEnabledFalse_IsNotConfiguredEvenWithUrl()
    {
        var options = LariObservabilityOptions.FromConfiguration(Config(
            ("Logging:Loki:Enabled", "false"),
            ("Logging:Loki:Url", "http://loki:3100")));

        Assert.False(options.LokiConfigured);
    }

    [Theory]
    [InlineData("Lari:Observability:Otlp:Endpoint", "not a url", "Lari:Observability:Otlp:Endpoint")]
    [InlineData("Lari:Observability:Otlp:Endpoint", "ftp://alloy:4317", "Lari:Observability:Otlp:Endpoint")]
    [InlineData("Logging:Loki:Url", "loki:3100", "Logging:Loki:Url")]
    [InlineData("Logging:Loki:Url", "/relative", "Logging:Loki:Url")]
    [InlineData("Lari:Observability:Otlp:Protocol", "udp", "Lari:Observability:Otlp:Protocol")]
    [InlineData("Lari:Observability:Traces:SamplingRatio", "1.5", "Lari:Observability:Traces:SamplingRatio")]
    [InlineData("Lari:Observability:Traces:SamplingRatio", "-0.1", "Lari:Observability:Traces:SamplingRatio")]
    [InlineData("Lari:Observability:Traces:SamplingRatio", "abc", "Lari:Observability:Traces:SamplingRatio")]
    [InlineData("Lari:Observability:Enabled", "maybe", "Lari:Observability:Enabled")]
    [InlineData("Logging:Loki:Enabled", "maybe", "Logging:Loki:Enabled")]
    public void InvalidValues_FailFastNamingTheKey(string key, string value, string expectedKey)
    {
        var ex = Assert.Throws<InvalidOperationException>(
            () => LariObservabilityOptions.FromConfiguration(Config((key, value))));

        Assert.Contains(expectedKey, ex.Message);
    }

    [Fact]
    public void UrlWithCredentials_IsRejectedWithoutPrintingTheSecret()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => LariObservabilityOptions.FromConfiguration(
            Config(("Logging:Loki:Url", "http://user:hunter2@loki:3100"))));

        Assert.Contains("Logging:Loki:Url", ex.Message);
        Assert.DoesNotContain("hunter2", ex.Message);
    }

    [Fact]
    public void InvalidUrl_DoesNotEchoTheValue()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => LariObservabilityOptions.FromConfiguration(
            Config(("Lari:Observability:Otlp:Endpoint", "s3cr3t-looking-value"))));

        Assert.DoesNotContain("s3cr3t-looking-value", ex.Message);
    }
}

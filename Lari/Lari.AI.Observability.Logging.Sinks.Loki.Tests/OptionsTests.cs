using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Observability.Logging.Sinks.Loki.Tests;

public class OptionsTests
{
    internal static IConfiguration Config(params (string Key, string? Value)[] entries) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(entries.Select(e => new KeyValuePair<string, string?>(e.Key, e.Value)))
            .Build();

    [Fact]
    public void Defaults_MatchTheSpecification()
    {
        var options = LokiSinkOptions.FromConfiguration(Config(("Logging:Loki:Url", "http://loki:3100")));

        Assert.True(options.IsConfigured);
        Assert.Equal(["service_name", "deployment_environment", "level"], options.Labels);
        Assert.True(options.StructuredMetadata);
        Assert.Equal(10_000, options.QueueMaxEvents);
        Assert.Equal(16L * 1024 * 1024, options.QueueMaxBytes);
        Assert.Equal(LokiDropPolicy.DropNewest, options.DropPolicy);
        Assert.Equal(1_000, options.BatchMaxEvents);
        Assert.Equal(1024 * 1024, options.BatchMaxBytes);
        Assert.Equal(TimeSpan.FromSeconds(2), options.BatchMaxWait);
        Assert.Equal(8 * 1024, options.MaxLineBytes);
        Assert.Equal(TimeSpan.FromSeconds(5), options.ShutdownTimeout);
        Assert.Null(options.TenantId);
    }

    [Fact]
    public void WithoutUrl_IsNotConfigured()
    {
        Assert.False(LokiSinkOptions.FromConfiguration(Config()).IsConfigured);
    }

    [Fact]
    public void Binds_AllKeys()
    {
        var options = LokiSinkOptions.FromConfiguration(Config(
            ("Logging:Loki:Url", "https://loki.example:3100"),
            ("Logging:Loki:TenantId", "home"),
            ("Logging:Loki:Labels", "service_name,level"),
            ("Logging:Loki:StructuredMetadata", "false"),
            ("Logging:Loki:Queue:MaxEvents", "500"),
            ("Logging:Loki:Queue:MaxBytes", "2 MiB"),
            ("Logging:Loki:Queue:DropPolicy", "DropOldest"),
            ("Logging:Loki:Batch:MaxEvents", "50"),
            ("Logging:Loki:Batch:MaxBytes", "512KiB"),
            ("Logging:Loki:Batch:MaxWait", "500ms"),
            ("Logging:Loki:MaxLineBytes", "4096"),
            ("Logging:Loki:ShutdownTimeout", "00:00:03")));

        Assert.Equal("home", options.TenantId);
        Assert.Equal(["service_name", "level"], options.Labels);
        Assert.False(options.StructuredMetadata);
        Assert.Equal(500, options.QueueMaxEvents);
        Assert.Equal(2L * 1024 * 1024, options.QueueMaxBytes);
        Assert.Equal(LokiDropPolicy.DropOldest, options.DropPolicy);
        Assert.Equal(50, options.BatchMaxEvents);
        Assert.Equal(512L * 1024, options.BatchMaxBytes);
        Assert.Equal(TimeSpan.FromMilliseconds(500), options.BatchMaxWait);
        Assert.Equal(4096, options.MaxLineBytes);
        Assert.Equal(TimeSpan.FromSeconds(3), options.ShutdownTimeout);
    }

    [Fact]
    public void Labels_BindFromIndexedKeys()
    {
        var options = LokiSinkOptions.FromConfiguration(Config(
            ("Logging:Loki:Labels:0", "service_name"),
            ("Logging:Loki:Labels:1", "level")));

        Assert.Equal(["service_name", "level"], options.Labels);
    }

    [Fact]
    public void EightLabels_AreAccepted()
    {
        var labels = string.Join(',', Enumerable.Range(0, 8).Select(i => "l" + i));

        var options = LokiSinkOptions.FromConfiguration(Config(("Logging:Loki:Labels", labels)));

        Assert.Equal(8, options.Labels.Count);
    }

    [Fact]
    public void NineLabels_FailAtStartupNamingTheKey()
    {
        var labels = string.Join(',', Enumerable.Range(0, 9).Select(i => "l" + i));

        var ex = Assert.Throws<InvalidOperationException>(
            () => LokiSinkOptions.FromConfiguration(Config(("Logging:Loki:Labels", labels))));

        Assert.Contains("Logging:Loki:Labels", ex.Message);
        Assert.Contains("8", ex.Message);
    }

    [Fact]
    public void Labels_ThatSanitizeToTheSameNameCountOnce()
    {
        var options = LokiSinkOptions.FromConfiguration(Config(("Logging:Loki:Labels", "a.b,a-b,a_b")));

        Assert.Equal(3, options.Labels.Count);
        Assert.Single(LokiLabelPolicy.SanitizeNames(options.Labels));
    }

    [Theory]
    [InlineData("Logging:Loki:Url", "loki:3100")]
    [InlineData("Logging:Loki:Url", "ftp://loki")]
    [InlineData("Logging:Loki:Queue:MaxEvents", "0")]
    [InlineData("Logging:Loki:Queue:MaxEvents", "-5")]
    [InlineData("Logging:Loki:Queue:MaxEvents", "many")]
    [InlineData("Logging:Loki:Queue:MaxBytes", "0")]
    [InlineData("Logging:Loki:Queue:MaxBytes", "lots")]
    [InlineData("Logging:Loki:Queue:DropPolicy", "DropEverything")]
    [InlineData("Logging:Loki:Batch:MaxEvents", "0")]
    [InlineData("Logging:Loki:Batch:MaxBytes", "-1")]
    [InlineData("Logging:Loki:Batch:MaxWait", "0s")]
    [InlineData("Logging:Loki:Batch:MaxWait", "soon")]
    [InlineData("Logging:Loki:MaxLineBytes", "10")]
    [InlineData("Logging:Loki:ShutdownTimeout", "0")]
    [InlineData("Logging:Loki:Enabled", "perhaps")]
    [InlineData("Logging:Loki:StructuredMetadata", "perhaps")]
    public void InvalidValues_FailFastNamingTheKey(string key, string value)
    {
        var ex = Assert.Throws<InvalidOperationException>(
            () => LokiSinkOptions.FromConfiguration(Config((key, value))));

        Assert.Contains(key, ex.Message);
        Assert.DoesNotContain(value + "'", ex.Message);
    }

    [Fact]
    public void BatchLargerThanQueue_IsRejected()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => LokiSinkOptions.FromConfiguration(Config(
            ("Logging:Loki:Queue:MaxEvents", "10"),
            ("Logging:Loki:Batch:MaxEvents", "20"))));

        Assert.Contains("Logging:Loki:Batch:MaxEvents", ex.Message);
    }

    [Fact]
    public void UrlWithCredentials_IsRejectedWithoutPrintingThem()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => LokiSinkOptions.FromConfiguration(
            Config(("Logging:Loki:Url", "http://admin:hunter2@loki:3100"))));

        Assert.Contains("Logging:Loki:Url", ex.Message);
        Assert.DoesNotContain("hunter2", ex.Message);
        Assert.DoesNotContain("admin", ex.Message);
    }

    [Theory]
    [InlineData("1024", 1024)]
    [InlineData("1KiB", 1024)]
    [InlineData("16 MiB", 16L * 1024 * 1024)]
    [InlineData("1kb", 1000)]
    [InlineData("2MB", 2_000_000)]
    public void Sizes_AcceptByteCountsAndUnits(string raw, long expected)
    {
        Assert.True(LokiSinkOptions.TryParseSize(raw, out var bytes));
        Assert.Equal(expected, bytes);
    }

    [Theory]
    [InlineData("2s", 2000)]
    [InlineData("2 s", 2000)]
    [InlineData("500ms", 500)]
    [InlineData("1m", 60000)]
    [InlineData("00:00:30", 30000)]
    public void Durations_AcceptSuffixesAndTimeSpans(string raw, double expectedMilliseconds)
    {
        Assert.True(LokiSinkOptions.TryParseDuration(raw, out var duration));
        Assert.Equal(expectedMilliseconds, duration.TotalMilliseconds);
    }

    [Fact]
    public void Environment_FallsBackToTheObservabilityKey()
    {
        var options = LokiSinkOptions.FromConfiguration(Config(("Lari:Observability:Environment", "staging")));

        Assert.Equal("staging", options.Environment);
    }
}

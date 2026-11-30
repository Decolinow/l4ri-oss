using Xunit;

namespace Lari.AI.Observability.Hosting.Tests;

public class LogPathSelectionTests
{
    private static LogPathSelection Select(params (string Key, string? Value)[] entries) =>
        LogPathSelection.Select(LariObservabilityOptions.FromConfiguration(LariObservabilityOptionsTests.Config(entries)));

    [Fact]
    public void Neither_SelectsNoneWithoutWarning()
    {
        var selection = Select();

        Assert.Equal(LogPath.None, selection.Path);
        Assert.Null(selection.Warning);
    }

    [Fact]
    public void OtlpOnly_SelectsOtlp()
    {
        var selection = Select(("Lari:Observability:Otlp:Endpoint", "http://alloy:4317"));

        Assert.Equal(LogPath.Otlp, selection.Path);
        Assert.Null(selection.Warning);
    }

    [Fact]
    public void LokiOnly_SelectsLoki()
    {
        var selection = Select(("Logging:Loki:Url", "http://loki:3100"));

        Assert.Equal(LogPath.Loki, selection.Path);
        Assert.Null(selection.Warning);
    }

    [Fact]
    public void Both_SelectsOtlpOnlyWithOneWarning()
    {
        var selection = Select(
            ("Lari:Observability:Otlp:Endpoint", "http://alloy:4317"),
            ("Logging:Loki:Url", "http://loki:3100"));

        Assert.Equal(LogPath.Otlp, selection.Path);
        Assert.Equal(LogPathSelection.BothConfiguredWarning, selection.Warning);
    }

    [Fact]
    public void OtlpEndpointWithLogsDisabled_FallsToLoki()
    {
        var selection = Select(
            ("Lari:Observability:Otlp:Endpoint", "http://alloy:4317"),
            ("Lari:Observability:Otlp:Logs:Enabled", "false"),
            ("Logging:Loki:Url", "http://loki:3100"));

        Assert.Equal(LogPath.Loki, selection.Path);
        Assert.Null(selection.Warning);
    }

    [Fact]
    public void MasterSwitchOff_SelectsNoneEvenWhenBothAreConfigured()
    {
        var selection = Select(
            ("Lari:Observability:Enabled", "false"),
            ("Lari:Observability:Otlp:Endpoint", "http://alloy:4317"),
            ("Logging:Loki:Url", "http://loki:3100"));

        Assert.Equal(LogPath.None, selection.Path);
        Assert.Null(selection.Warning);
    }
}

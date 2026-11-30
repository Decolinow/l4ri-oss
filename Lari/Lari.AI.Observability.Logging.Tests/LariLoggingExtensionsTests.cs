using Microsoft.Extensions.Configuration;
using Serilog;
using Serilog.Events;
using Xunit;

namespace Lari.AI.Observability.Logging.Tests;

public class LariLoggingExtensionsTests
{
    private static IConfiguration BuildConfiguration(params (string Key, string Value)[] entries) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(entries.Select(e => new KeyValuePair<string, string?>(e.Key, e.Value)))
            .Build();

    [Fact]
    public void ApplyLogLevels_WithoutConfiguration_DefaultsToInformation()
    {
        var configuration = BuildConfiguration();
        var loggerConfiguration = new LoggerConfiguration();

        LariLoggingExtensions.ApplyLogLevels(loggerConfiguration, configuration);
        using var logger = loggerConfiguration.CreateLogger();

        Assert.False(logger.IsEnabled(LogEventLevel.Debug));
        Assert.True(logger.IsEnabled(LogEventLevel.Information));
    }

    [Fact]
    public void ApplyLogLevels_WithDebugDefault_EnablesDebug()
    {
        var configuration = BuildConfiguration(("Logging:LogLevel:Default", "Debug"));
        var loggerConfiguration = new LoggerConfiguration();

        LariLoggingExtensions.ApplyLogLevels(loggerConfiguration, configuration);
        using var logger = loggerConfiguration.CreateLogger();

        Assert.True(logger.IsEnabled(LogEventLevel.Debug));
    }

    [Fact]
    public void ApplyLogLevels_WithCategoryOverride_RestrictsThatCategory()
    {
        var configuration = BuildConfiguration(
            ("Logging:LogLevel:Default", "Debug"),
            ("Logging:LogLevel:Microsoft.AspNetCore", "Warning"));
        var loggerConfiguration = new LoggerConfiguration();

        LariLoggingExtensions.ApplyLogLevels(loggerConfiguration, configuration);
        using var logger = loggerConfiguration.CreateLogger();

        var aspNetCoreLogger = logger.ForContext("SourceContext", "Microsoft.AspNetCore.Hosting.Diagnostics");

        Assert.True(logger.IsEnabled(LogEventLevel.Debug));
        Assert.False(aspNetCoreLogger.IsEnabled(LogEventLevel.Information));
        Assert.True(aspNetCoreLogger.IsEnabled(LogEventLevel.Warning));
    }

    [Fact]
    public void ApplyLogLevels_DefaultsHttpClientCategoriesToWarning()
    {
        var configuration = BuildConfiguration(("Logging:LogLevel:Default", "Debug"));
        var loggerConfiguration = new LoggerConfiguration();

        LariLoggingExtensions.ApplyLogLevels(loggerConfiguration, configuration);
        using var logger = loggerConfiguration.CreateLogger();

        var httpLogger = logger.ForContext("SourceContext", "System.Net.Http.HttpClient.lari.LogicalHandler");
        var factoryLogger = logger.ForContext("SourceContext", "Microsoft.Extensions.Http.DefaultHttpClientFactory");

        Assert.False(httpLogger.IsEnabled(LogEventLevel.Debug));
        Assert.True(httpLogger.IsEnabled(LogEventLevel.Warning));
        Assert.False(factoryLogger.IsEnabled(LogEventLevel.Information));
    }

    [Fact]
    public void ApplyLogLevels_AllowsExplicitHttpDebugOverride()
    {
        var configuration = BuildConfiguration(
            ("Logging:LogLevel:Default", "Information"),
            ("Logging:LogLevel:System.Net.Http.HttpClient", "Debug"));
        var loggerConfiguration = new LoggerConfiguration();

        LariLoggingExtensions.ApplyLogLevels(loggerConfiguration, configuration);
        using var logger = loggerConfiguration.CreateLogger();

        var httpLogger = logger.ForContext("SourceContext", "System.Net.Http.HttpClient.lari.LogicalHandler");

        Assert.True(httpLogger.IsEnabled(LogEventLevel.Debug));
    }

    [Fact]
    public void ConsoleOutputTemplateIncludesSourceContext()
    {
        Assert.Contains("{SourceContext}", LariLoggingExtensions.ConsoleOutputTemplate);
    }

    [Theory]
    [InlineData("Trace", LogEventLevel.Verbose)]
    [InlineData("Debug", LogEventLevel.Debug)]
    [InlineData("Information", LogEventLevel.Information)]
    [InlineData("Warning", LogEventLevel.Warning)]
    [InlineData("Error", LogEventLevel.Error)]
    [InlineData("Critical", LogEventLevel.Fatal)]
    [InlineData("None", LogEventLevel.Fatal)]
    [InlineData("Verbose", LogEventLevel.Verbose)]
    public void ParseLevel_MapsMicrosoftExtensionsLoggingNames(string input, LogEventLevel expected)
    {
        Assert.Equal(expected, LariLoggingExtensions.ParseLevel(input));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("NotALevel")]
    public void ParseLevel_ReturnsNullForMissingOrInvalidValues(string? input)
    {
        Assert.Null(LariLoggingExtensions.ParseLevel(input));
    }
}

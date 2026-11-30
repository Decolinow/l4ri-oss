using Microsoft.Extensions.Configuration;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Sinks.Elasticsearch;
using Xunit;

namespace Lari.AI.Observability.Logging.Sinks.ElasticSearch.Tests;

public class ElasticSearchLoggingExtensionsTests
{
    private sealed class CapturingSink : ILogEventSink
    {
        public List<LogEvent> Events { get; } = [];

        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }

    private static IConfiguration Config(params (string Key, string? Value)[] entries) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(entries.Select(e => new KeyValuePair<string, string?>(e.Key, e.Value)))
            .Build();

    private static ElasticsearchSinkOptions? Started(params (string Key, string? Value)[] entries)
    {
        ElasticsearchSinkOptions? captured = null;
        ElasticSearchLoggingExtensions.AddElasticSearchSink(
            new LoggerConfiguration(),
            Config(entries),
            (_, options) => captured = options);
        return captured;
    }

    public static TheoryData<string?, string?, bool> FlagMatrix => new()
    {
        { null, null, false },
        { null, "", false },
        { null, "http://es:9200", false },
        { "false", "http://es:9200", false },
        { "false", "", false },
        { "true", "", false },
        { "true", null, false },
        { "true", "http://es:9200", true },
        { "TRUE", "http://es:9200", true },
    };

    [Theory]
    [MemberData(nameof(FlagMatrix))]
    public void Sink_StartsOnlyWhenEnabledAndUrlPresent(string? enabled, string? url, bool expectedStarted)
    {
        var options = Started(("Logging:ElasticSearch:Enabled", enabled), ("Logging:ElasticSearch:Url", url));

        Assert.Equal(expectedStarted, options is not null);
    }

    [Fact]
    public void Sink_WithUrlAloneDoesNotStart()
    {
        Assert.Null(Started(("Logging:ElasticSearch:Url", "http://elasticsearch.invalid:9200")));
    }

    [Fact]
    public void Sink_WithNoKeysDoesNotStart()
    {
        Assert.Null(Started());
    }

    [Fact]
    public void Sink_WithInvalidEnabledValue_FailsFastNamingTheKey()
    {
        var ex = Assert.Throws<InvalidOperationException>(
            () => Started(("Logging:ElasticSearch:Enabled", "yes"), ("Logging:ElasticSearch:Url", "http://es:9200")));

        Assert.Contains("Logging:ElasticSearch:Enabled", ex.Message);
    }

    [Fact]
    public void EnabledSink_UsesDefaultIndexFormatAndTemplate()
    {
        var options = Started(("Logging:ElasticSearch:Enabled", "true"), ("Logging:ElasticSearch:Url", "http://es:9200"))!;

        Assert.Equal(ElasticSearchLoggingExtensions.DefaultIndexFormat, options.IndexFormat);
        Assert.True(options.AutoRegisterTemplate);
        Assert.Equal(AutoRegisterTemplateVersion.ESv8, options.AutoRegisterTemplateVersion);
    }

    [Fact]
    public void EnabledSink_ReadsCustomIndexFormat()
    {
        var options = Started(
            ("Logging:ElasticSearch:Enabled", "true"),
            ("Logging:ElasticSearch:Url", "http://es:9200"),
            ("Logging:ElasticSearch:IndexFormat", "custom-{0:yyyy.MM}"))!;

        Assert.Equal("custom-{0:yyyy.MM}", options.IndexFormat);
    }

    [Fact]
    public void EnabledSink_ConfiguresBasicAuthOnlyWhenUsernameIsSet()
    {
        var withAuth = Started(
            ("Logging:ElasticSearch:Enabled", "true"),
            ("Logging:ElasticSearch:Url", "http://es:9200"),
            ("Logging:ElasticSearch:Username", "elastic"),
            ("Logging:ElasticSearch:Password", "pw"))!;
        var withoutAuth = Started(
            ("Logging:ElasticSearch:Enabled", "true"),
            ("Logging:ElasticSearch:Url", "http://es:9200"))!;

        var connection = new Elasticsearch.Net.ConnectionConfiguration(new Uri("http://es:9200"));
        var configuredWithAuth = withAuth.ModifyConnectionSettings(connection);
        Assert.Equal("elastic", ((Elasticsearch.Net.IConnectionConfigurationValues)configuredWithAuth).BasicAuthenticationCredentials?.Username);
        Assert.Null(((Elasticsearch.Net.IConnectionConfigurationValues)withoutAuth.ModifyConnectionSettings(new Elasticsearch.Net.ConnectionConfiguration(new Uri("http://es:9200")))).BasicAuthenticationCredentials);
    }

    [Fact]
    public void Redaction_AppliesToTheElasticSearchSinkBeforeItReceivesEvents()
    {
        var elastic = new CapturingSink();
        var configuration = Config(
            ("Logging:ElasticSearch:Enabled", "true"),
            ("Logging:ElasticSearch:Url", "http://es:9200"));

        using var logger = LariLoggingExtensions.CreateLariLogger(
            configuration,
            "tests",
            sinks => ElasticSearchLoggingExtensions.AddElasticSearchSink(
                sinks,
                configuration,
                (config, _) => config.WriteTo.Sink(elastic)));

        logger.Information("Welcome {Email} using {Password}", "maria@example.com", "hunter2");

        var logged = Assert.Single(elastic.Events);
        var text = logged.RenderMessage() + string.Join(' ', logged.Properties.Values.Select(v => v.ToString()));
        Assert.DoesNotContain("maria@example.com", text);
        Assert.DoesNotContain("hunter2", text);
    }

    [Fact]
    public void Redaction_DoesNotReachElasticSearchWhenTheSinkIsDisabled()
    {
        var elastic = new CapturingSink();
        var configuration = Config(("Logging:ElasticSearch:Url", "http://es:9200"));

        using var logger = LariLoggingExtensions.CreateLariLogger(
            configuration,
            "tests",
            sinks => ElasticSearchLoggingExtensions.AddElasticSearchSink(
                sinks,
                configuration,
                (config, _) => config.WriteTo.Sink(elastic)));

        logger.Information("hello");

        Assert.Empty(elastic.Events);
    }

    [Fact]
    public void PublicOverload_WithUrlAlone_DoesNotAddASink()
    {
        var configuration = Config(("Logging:ElasticSearch:Url", "http://127.0.0.1:1"));
        var loggerConfiguration = new LoggerConfiguration();

        loggerConfiguration.AddElasticSearchSink(configuration);
        using var logger = loggerConfiguration.CreateLogger();

        logger.Information("no sink, no network");
    }
}

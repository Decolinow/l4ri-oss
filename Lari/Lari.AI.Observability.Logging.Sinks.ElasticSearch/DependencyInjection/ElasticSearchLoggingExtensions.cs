using Microsoft.Extensions.Configuration;
using Serilog;
using Serilog.Sinks.Elasticsearch;

namespace Lari.AI.Observability.Logging.Sinks.ElasticSearch;

/// <summary>Adds the Elasticsearch log sink to a Serilog configuration.</summary>
public static class ElasticSearchLoggingExtensions
{
    /// <summary>Default index name format: one index per day, <c>lari-logs-yyyy.MM.dd</c>.</summary>
    public const string DefaultIndexFormat = "lari-logs-{0:yyyy.MM.dd}";

    /// <summary>
    /// Adds the Elasticsearch sink only when <c>Logging:ElasticSearch:Enabled</c> is
    /// <c>true</c> and <c>Logging:ElasticSearch:Url</c> is set. A URL on its own does
    /// not start the sink; there is no compatibility shim.
    /// </summary>
    public static void AddElasticSearchSink(this LoggerConfiguration loggerConfiguration, IConfiguration configuration)
    {
        AddElasticSearchSink(
            loggerConfiguration,
            configuration,
            static (config, options) => config.WriteTo.Elasticsearch(options));
    }

    internal static void AddElasticSearchSink(
        LoggerConfiguration loggerConfiguration,
        IConfiguration configuration,
        Action<LoggerConfiguration, ElasticsearchSinkOptions> writeSink)
    {
        var options = CreateOptions(configuration);
        if (options is null) return;

        writeSink(loggerConfiguration, options);
    }

    internal static bool IsEnabled(IConfiguration configuration)
    {
        var value = configuration["Logging:ElasticSearch:Enabled"];
        if (string.IsNullOrWhiteSpace(value)) return false;
        if (!bool.TryParse(value, out var enabled))
            throw new InvalidOperationException("Logging:ElasticSearch:Enabled must be 'true' or 'false'.");

        return enabled;
    }

    internal static ElasticsearchSinkOptions? CreateOptions(IConfiguration configuration)
    {
        if (!IsEnabled(configuration)) return null;

        var elasticUrl = configuration["Logging:ElasticSearch:Url"];
        if (string.IsNullOrEmpty(elasticUrl)) return null;

        var indexFormat = configuration["Logging:ElasticSearch:IndexFormat"]
            ?? DefaultIndexFormat;
        var username = configuration["Logging:ElasticSearch:Username"];
        var password = configuration["Logging:ElasticSearch:Password"];

        return new ElasticsearchSinkOptions(new Uri(elasticUrl))
        {
            AutoRegisterTemplate = true,
            AutoRegisterTemplateVersion = AutoRegisterTemplateVersion.ESv8,
            IndexFormat = indexFormat,
            ModifyConnectionSettings = connection =>
                string.IsNullOrWhiteSpace(username)
                    ? connection
                    : connection.BasicAuthentication(username, password)
        };
    }
}

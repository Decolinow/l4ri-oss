using System.Text.Json;
using Lari.AI.Observability.Logging.Naming;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Observability.Logging.Sinks.Loki.Tests;

/// <summary>The JSON body keys of the Loki sink are snake case; the repeated resource fields are left out.</summary>
public class LokiEntryFactoryNamingTests
{
    private static JsonElement Body(Action<LokiSinkOptions>? configure, params (string Name, object? Value)[] properties)
    {
        var options = Harness.DefaultOptions();
        configure?.Invoke(options);
        var entry = new LokiEntryFactory(options).Create(TestEvents.Make("x", properties: properties));
        return JsonDocument.Parse(entry.Line).RootElement.Clone();
    }

    [Fact]
    public void BodyKeys_AreSnakeCase()
    {
        var body = Body(null, ("RunId", "r1"), ("TenantHash", "abc"), ("ErrorCode", "e"), ("ElapsedMs", 3), ("HTTPStatus", 500));

        Assert.Equal("r1", body.GetProperty("run_id").GetString());
        Assert.Equal("abc", body.GetProperty("tenant_hash").GetString());
        Assert.Equal("e", body.GetProperty("error_code").GetString());
        Assert.Equal(3, body.GetProperty("elapsed_ms").GetInt32());
        Assert.Equal(500, body.GetProperty("http_status").GetInt32());
        Assert.False(body.TryGetProperty("RunId", out _));
        Assert.False(body.TryGetProperty("TenantHash", out _));
    }

    [Fact]
    public void ADuplicateOfAnAlreadySnakeName_IsDroppedAndTheSnakeValueKept()
    {
        var body = Body(null, ("SessionId", "converted"), ("session_id", "native"));

        Assert.Equal("native", body.GetProperty("session_id").GetString());
        Assert.Equal(1, body.EnumerateObject().Count(p => p.Name == "session_id"));
    }

    [Fact]
    public void Preserve_KeepsTheNamesOfTheCode()
    {
        var body = Body(o => o.PropertyNames = LogPropertyNames.Preserve, ("RunId", "r1"));

        Assert.Equal("r1", body.GetProperty("RunId").GetString());
        Assert.False(body.TryGetProperty("run_id", out _));
    }

    [Fact]
    public void MetadataIsStillFound_FromTheOriginalNames()
    {
        var options = Harness.DefaultOptions();
        var entry = new LokiEntryFactory(options).Create(
            TestEvents.Make("x", properties: [("TenantId", "tenant-a"), ("CorrelationId", "corr-1"), ("SourceContext", "Lari.X"), ("RunId", "r1")]));

        var names = entry.Metadata.ToDictionary(static p => p.Key, static p => p.Value);
        Assert.Equal("tenant-a", names["tenant_id"]);
        Assert.Equal("corr-1", names["correlation_id"]);
        Assert.Equal("Lari.X", names["source_context"]);
        using var json = JsonDocument.Parse(entry.Line);
        Assert.False(json.RootElement.TryGetProperty("tenant_id", out _));
        Assert.Equal("r1", json.RootElement.GetProperty("run_id").GetString());
    }

    [Fact]
    public void ResourceFields_AreAbsentByDefaultAndPresentWithTheOption()
    {
        var properties = new (string, object?)[] { ("service.version", "1.2.3"), ("deployment.environment", "prod"), ("RunId", "r1") };

        var byDefault = Body(null, properties);
        var included = Body(o => o.IncludeResourceFields = true, properties);

        Assert.False(byDefault.TryGetProperty("service.version", out _));
        Assert.False(byDefault.TryGetProperty("deployment.environment", out _));
        Assert.Equal("1.2.3", included.GetProperty("service.version").GetString());
        Assert.Equal("prod", included.GetProperty("deployment.environment").GetString());
    }

    [Fact]
    public void TheResourceFieldsStayAsLabels()
    {
        var entry = new LokiEntryFactory(Harness.DefaultOptions()).Create(TestEvents.Make("x", properties: [("service.version", "1.2.3")]));

        Assert.Equal("test", entry.Labels.First(static l => l.Key == "deployment_environment").Value);
        Assert.Equal("Lari.AI.Api", entry.Labels.First(static l => l.Key == "service_name").Value);
    }

    [Fact]
    public void TheOptionsAreReadFromConfiguration()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Logging:Loki:Url"] = "http://loki:3100",
            ["Logging:Loki:PropertyNames"] = "Preserve",
            ["Logging:Loki:IncludeResourceFields"] = "true",
        }).Build();

        var options = LokiSinkOptions.FromConfiguration(configuration);

        Assert.Equal(LogPropertyNames.Preserve, options.PropertyNames);
        Assert.True(options.IncludeResourceFields);
        Assert.Equal(LogPropertyNames.SnakeCase, LokiSinkOptions.FromConfiguration(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Logging:Loki:Url"] = "http://loki:3100" }).Build()).PropertyNames);
    }
}

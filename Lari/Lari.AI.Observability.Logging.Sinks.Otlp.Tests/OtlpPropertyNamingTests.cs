using Lari.AI.Observability.Logging.Naming;
using Serilog.Core;
using Serilog.Events;
using Serilog.Parsing;
using Xunit;

namespace Lari.AI.Observability.Logging.Sinks.Otlp.Tests;

/// <summary>The OTLP log sink exports snake case attribute names; exclusions are evaluated on the original name.</summary>
public class OtlpPropertyNamingTests
{
    private sealed class Capture : ILogEventSink
    {
        public List<LogEvent> Events { get; } = [];

        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }

    private static LogEvent Event(params (string Name, object Value)[] properties) =>
        new(
            DateTimeOffset.UtcNow,
            LogEventLevel.Information,
            null,
            new MessageTemplateParser().Parse("x"),
            properties.Select(static p => new LogEventProperty(p.Name, new ScalarValue(p.Value))));

    private static Dictionary<string, object?> Emit(
        LogPropertyNames names,
        IEnumerable<string> excluded,
        params (string Name, object Value)[] properties)
    {
        var capture = new Capture();
        new PropertyFilteringSink(capture, excluded, dropDuplicateTraceProperties: true, names).Emit(Event(properties));
        return Assert.Single(capture.Events).Properties.ToDictionary(static p => p.Key, static p => ((ScalarValue)p.Value).Value);
    }

    [Fact]
    public void TheExporterReceivesSnakeCaseAttributes()
    {
        var sent = Emit(LogPropertyNames.SnakeCase, [], ("RunId", "r1"), ("TenantHash", "abc"), ("tenant_id", "t"), ("SourceContext", "Lari.X"));

        Assert.Equal(["run_id", "source_context", "tenant_hash", "tenant_id"], sent.Keys.Order().ToArray());
        Assert.Equal("r1", sent["run_id"]);
    }

    [Fact]
    public void ExcludedNames_AreEvaluatedBeforeTheRename()
    {
        var sent = Emit(LogPropertyNames.SnakeCase, ["RequestId"], ("RequestId", "req"), ("RunId", "r1"));

        Assert.Equal(["run_id"], sent.Keys.ToArray());
    }

    [Fact]
    public void ARenamedNameThatEqualsAnExcludedOne_IsNotDropped()
    {
        // "request_id" is not the excluded "RequestId": the list names what the code wrote.
        var sent = Emit(LogPropertyNames.SnakeCase, ["RequestId"], ("request_id", "native"));

        Assert.Equal("native", sent["request_id"]);
    }

    [Fact]
    public void ADuplicateOfASnakeName_KeepsTheSnakeValue()
    {
        var sent = Emit(LogPropertyNames.SnakeCase, [], ("TenantId", "converted"), ("tenant_id", "native"));

        Assert.Equal("native", Assert.Single(sent).Value);
    }

    [Fact]
    public void TheMessageStillRendersAfterTheRename_BecauseTheTemplateTokensFollow()
    {
        var capture = new Capture();
        var template = new MessageTemplateParser().Parse("Run {RunId} took {ElapsedMs,5:N0} ms {@TenantHash}");
        var evt = new LogEvent(
            DateTimeOffset.UtcNow,
            LogEventLevel.Information,
            null,
            template,
            [
                new LogEventProperty("RunId", new ScalarValue("r1")),
                new LogEventProperty("ElapsedMs", new ScalarValue(1234)),
                new LogEventProperty("TenantHash", new ScalarValue("abc")),
            ]);

        new PropertyFilteringSink(capture, [], dropDuplicateTraceProperties: true).Emit(evt);

        var sent = Assert.Single(capture.Events);
        Assert.Equal(evt.RenderMessage(System.Globalization.CultureInfo.InvariantCulture), sent.RenderMessage(System.Globalization.CultureInfo.InvariantCulture));
        Assert.DoesNotContain("{", sent.RenderMessage(), StringComparison.Ordinal);
        Assert.Equal("Run {run_id} took {elapsed_ms,5:N0} ms {@tenant_hash}", sent.MessageTemplate.Text);
    }

    [Fact]
    public void ARenderedPropertyThatCollidesWithASnakeName_KeepsItsOwnNameSoTheMessageRenders()
    {
        var capture = new Capture();
        var evt = new LogEvent(
            DateTimeOffset.UtcNow,
            LogEventLevel.Information,
            null,
            new MessageTemplateParser().Parse("Tenant {TenantId}"),
            [new LogEventProperty("TenantId", new ScalarValue("t1")), new LogEventProperty("tenant_id", new ScalarValue("t1"))]);

        new PropertyFilteringSink(capture, [], dropDuplicateTraceProperties: true).Emit(evt);

        Assert.Equal("Tenant \"t1\"", Assert.Single(capture.Events).RenderMessage());
    }

    [Fact]
    public void Preserve_ExportsTheNamesOfTheCode()
    {
        var sent = Emit(LogPropertyNames.Preserve, [], ("RunId", "r1"));

        Assert.Equal(["RunId"], sent.Keys.ToArray());
    }

    [Fact]
    public void TheDefaultExclusionsIncludeTheResourceFields()
    {
        Assert.Contains("service.version", OtlpLogSinkOptions.DefaultExcludedProperties);
        Assert.Contains("deployment.environment", OtlpLogSinkOptions.DefaultExcludedProperties);
        Assert.Equal(LogPropertyNames.SnakeCase, new OtlpLogSinkOptions().PropertyNames);
    }

    [Fact]
    public void WithTheDefaultOptions_TheResourceFieldsAreNotRepeatedAsAttributes()
    {
        var sent = Emit(
            LogPropertyNames.SnakeCase,
            OtlpLogSinkOptions.DefaultExcludedProperties,
            ("service.version", "1.2.3"),
            ("deployment.environment", "prod"),
            ("RunId", "r1"));

        Assert.Equal(["run_id"], sent.Keys.ToArray());
    }
}

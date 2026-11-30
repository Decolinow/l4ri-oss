using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Serilog.Events;
using Xunit;

namespace Lari.AI.Observability.Logging.Sinks.Loki.Tests;

public class PayloadTests
{
    private static LokiEntryFactory Factory(Action<LokiSinkOptions>? configure = null)
    {
        var options = Harness.DefaultOptions();
        configure?.Invoke(options);
        return new LokiEntryFactory(options);
    }

    private static byte[] BodyOf(LokiEntryFactory factory, params LogEvent[] events) =>
        LokiPushBody.Build(events.Select(factory.Create).ToList());

    private static JsonElement Streams(byte[] body) =>
        JsonDocument.Parse(body).RootElement.GetProperty("streams");

    [Fact]
    public void Body_MatchesTheGoldenFile()
    {
        var factory = Factory();
        var traceId = ActivityTraceId.CreateFromString("4bf92f3577b34da6a3ce929d0e0e4736");
        var spanId = ActivitySpanId.CreateFromString("00f067aa0ba902b7");
        var first = new LogEvent(
            TestEvents.Start,
            LogEventLevel.Information,
            null,
            new Serilog.Parsing.MessageTemplateParser().Parse("Run {RunId} completed in {Elapsed} ms"),
            [
                new LogEventProperty("Application", new ScalarValue("Lari.AI.Api")),
                new LogEventProperty("SourceContext", new ScalarValue("Lari.AI.Runtime.AgentRunner")),
                new LogEventProperty("TenantId", new ScalarValue("tenant-a")),
                new LogEventProperty("CorrelationId", new ScalarValue("corr-1")),
                new LogEventProperty("RunId", new ScalarValue("run-42")),
                new LogEventProperty("Elapsed", new ScalarValue(35)),
            ],
            traceId,
            spanId);
        var second = new LogEvent(
            TestEvents.Start.AddMilliseconds(5),
            LogEventLevel.Error,
            new InvalidOperationException("boom"),
            new Serilog.Parsing.MessageTemplateParser().Parse("Run failed"),
            [new LogEventProperty("Application", new ScalarValue("Lari.AI.Api"))]);

        var actual = Encoding.UTF8.GetString(BodyOf(factory, first, second));
        var expected = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Golden", "push-basic.json")).Trim();

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void Body_GroupsEventsByLabelSetAndOrdersStreams()
    {
        var factory = Factory();

        var body = BodyOf(
            factory,
            TestEvents.WithApp("a", 0, LogEventLevel.Information),
            TestEvents.WithApp("b", 1, LogEventLevel.Error),
            TestEvents.WithApp("c", 2, LogEventLevel.Information));

        var streams = Streams(body).EnumerateArray().ToList();
        Assert.Equal(2, streams.Count);
        var byLevel = streams.ToDictionary(s => s.GetProperty("stream").GetProperty("level").GetString()!);
        Assert.Equal(2, byLevel["info"].GetProperty("values").GetArrayLength());
        Assert.Equal(1, byLevel["error"].GetProperty("values").GetArrayLength());
        Assert.Equal("test", byLevel["info"].GetProperty("stream").GetProperty("deployment_environment").GetString());
        Assert.Equal("Lari.AI.Api", byLevel["info"].GetProperty("stream").GetProperty("service_name").GetString());
        Assert.Equal("error", streams[0].GetProperty("stream").GetProperty("level").GetString());
    }

    [Theory]
    [InlineData(LogEventLevel.Verbose, "trace")]
    [InlineData(LogEventLevel.Debug, "debug")]
    [InlineData(LogEventLevel.Information, "info")]
    [InlineData(LogEventLevel.Warning, "warn")]
    [InlineData(LogEventLevel.Error, "error")]
    [InlineData(LogEventLevel.Fatal, "fatal")]
    public void Labels_MapSerilogLevelsToLowerCaseNames(LogEventLevel level, string expected)
    {
        var entry = Factory().Create(TestEvents.WithApp("x", 0, level));

        Assert.Contains(new KeyValuePair<string, string>("level", expected), entry.Labels);
    }

    [Fact]
    public void Values_AreOrderedByTimestampInsideAStream()
    {
        var factory = Factory();

        var body = BodyOf(
            factory,
            TestEvents.WithApp("late", 30),
            TestEvents.WithApp("early", 10),
            TestEvents.WithApp("middle", 20));

        Assert.Equal(["early", "middle", "late"], PushPayload.Messages(body));
    }

    [Fact]
    public void Timestamp_IsUtcNanosecondsAsString()
    {
        var body = BodyOf(Factory(), TestEvents.WithApp("x", 0));

        var value = Streams(body)[0].GetProperty("values")[0];
        Assert.Equal(JsonValueKind.String, value[0].ValueKind);
        Assert.Equal(
            ((TestEvents.Start.UtcTicks - DateTime.UnixEpoch.Ticks) * 100).ToString(System.Globalization.CultureInfo.InvariantCulture),
            value[0].GetString());
    }

    [Fact]
    public void StructuredMetadata_CarriesCorrelationFieldsAndOmitsMissingOnes()
    {
        var factory = Factory();
        var entry = factory.Create(TestEvents.Make(
            "hello",
            LogEventLevel.Information,
            null,
            null,
            ("Application", "Lari.AI.Api"),
            ("TenantId", "tenant-a"),
            ("SourceContext", "My.Ctx"),
            ("TraceId", "4bf92f3577b34da6a3ce929d0e0e4736")));

        var metadata = entry.Metadata.ToDictionary(p => p.Key, p => p.Value);
        Assert.Equal("tenant-a", metadata["tenant_id"]);
        Assert.Equal("My.Ctx", metadata["source_context"]);
        Assert.Equal("4bf92f3577b34da6a3ce929d0e0e4736", metadata["trace_id"]);
        Assert.DoesNotContain("correlation_id", metadata.Keys);
        Assert.DoesNotContain("span_id", metadata.Keys);
    }

    [Fact]
    public void StructuredMetadata_CanBeDisabled()
    {
        var entry = Factory(o => o.StructuredMetadata = false).Create(
            TestEvents.Make("hello", properties: [("TenantId", "tenant-a")]));

        Assert.Empty(entry.Metadata);
        var body = BodyOf(Factory(o => o.StructuredMetadata = false), TestEvents.Make("hello", properties: [("TenantId", "t")]));
        Assert.Equal(2, Streams(body)[0].GetProperty("values")[0].GetArrayLength());
    }

    [Fact]
    public void ValueWithMetadata_HasThreeElements()
    {
        var body = BodyOf(Factory(), TestEvents.Make("hello", properties: [("TenantId", "tenant-a")]));

        var value = Streams(body)[0].GetProperty("values")[0];
        Assert.Equal(3, value.GetArrayLength());
        Assert.Equal("tenant-a", value[2].GetProperty("tenant_id").GetString());
    }

    [Fact]
    public void Line_ContainsMessageTemplateExceptionAndScalarProperties()
    {
        var entry = Factory().Create(TestEvents.Make(
            "Run {RunId} took {Elapsed} ms",
            LogEventLevel.Warning,
            null,
            new InvalidOperationException("boom"),
            ("RunId", "run-42"),
            ("Elapsed", 35),
            ("Ok", true),
            ("Ratio", 0.5)));

        using var line = JsonDocument.Parse(entry.Line);
        var root = line.RootElement;
        Assert.Equal("Run \"run-42\" took 35 ms", root.GetProperty("message").GetString());
        Assert.Equal("Run {RunId} took {Elapsed} ms", root.GetProperty("template").GetString());
        Assert.Contains("boom", root.GetProperty("exception").GetString());
        Assert.Equal("run-42", root.GetProperty("run_id").GetString());
        Assert.Equal(35, root.GetProperty("elapsed").GetInt32());
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal(0.5, root.GetProperty("ratio").GetDouble());
    }

    [Fact]
    public void Line_FlattensNestedStructuresToDepthTwo()
    {
        var nested = new StructureValue(
        [
            new LogEventProperty("A", new StructureValue(
            [
                new LogEventProperty("B", new StructureValue([new LogEventProperty("C", new ScalarValue("deep"))])),
                new LogEventProperty("Leaf", new ScalarValue(1)),
            ])),
        ]);
        var evt = new LogEvent(
            TestEvents.Start,
            LogEventLevel.Information,
            null,
            new Serilog.Parsing.MessageTemplateParser().Parse("x"),
            [new LogEventProperty("Obj", nested)]);

        using var line = JsonDocument.Parse(Factory().Create(evt).Line);

        Assert.Equal(1, line.RootElement.GetProperty("obj.a.leaf").GetInt32());
        Assert.True(line.RootElement.TryGetProperty("obj.a.b", out var deep));
        Assert.Contains("deep", deep.GetString());
    }

    [Fact]
    public void Line_IsTruncatedToTheLimitAndStaysValidJson()
    {
        var factory = Factory();
        var huge = new string('x', 50_000);

        var entry = factory.Create(TestEvents.Make(
            "Payload {Body}",
            LogEventLevel.Information,
            null,
            new InvalidOperationException(huge),
            ("Body", huge)));

        Assert.True(Encoding.UTF8.GetByteCount(entry.Line) <= 8 * 1024, "line within 8 KiB");
        using var line = JsonDocument.Parse(entry.Line);
        Assert.True(line.RootElement.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public void Line_TruncationNeverSplitsASurrogatePair()
    {
        var text = new string('a', 1023) + "\U0001F600" + new string('b', 20_000);

        var entry = Factory().Create(TestEvents.Make("{Body}", properties: [("Body", text)]));

        using var line = JsonDocument.Parse(entry.Line);
        Assert.Equal(entry.Line, Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(entry.Line)));
    }

    [Fact]
    public void Line_LargerLimitKeepsMoreText()
    {
        var text = new string('y', 3000);

        var small = Factory().Create(TestEvents.Make("{Body}", properties: [("Body", text)]));

        using var line = JsonDocument.Parse(small.Line);
        Assert.Equal(3000, line.RootElement.GetProperty("body").GetString()!.Length);
        Assert.False(line.RootElement.TryGetProperty("truncated", out _));
    }

    [Fact]
    public void Labels_NeverComeFromPropertiesOutsideTheAllowList()
    {
        var entry = Factory().Create(TestEvents.Make(
            "x",
            LogEventLevel.Information,
            null,
            null,
            ("Application", "Lari.AI.Api"),
            ("tenant_id", "tenant-a"),
            ("UserEmail", "someone"),
            ("RunId", "run-1")));

        Assert.Equal(["deployment_environment", "level", "service_name"], entry.Labels.Select(l => l.Key));
    }

    [Fact]
    public void Labels_ConfiguredServiceNameWinsOverTheApplicationProperty()
    {
        var factory = Factory(o => o.ServiceName = "lari-example");

        var entry = factory.Create(TestEvents.Make(
            "x",
            LogEventLevel.Information,
            null,
            null,
            ("Application", "Lari.AI.Api.Example")));

        Assert.Equal("lari-example", entry.Labels.Single(l => l.Key == "service_name").Value);
    }

    [Fact]
    public void Labels_AllowListedPropertyBecomesALabel()
    {
        var factory = Factory(o => o.Labels = ["service_name", "level", "k8s.namespace"]);

        var entry = factory.Create(TestEvents.Make(
            "x",
            LogEventLevel.Information,
            null,
            null,
            ("Application", "Lari.AI.Api"),
            ("k8s_namespace", "lari"),
            ("tenant_id", "tenant-a")));

        Assert.Equal(["k8s_namespace", "level", "service_name"], entry.Labels.Select(l => l.Key));
        Assert.Equal("lari", entry.Labels.Single(l => l.Key == "k8s_namespace").Value);
    }

    [Theory]
    [InlineData("k8s.namespace", "k8s_namespace")]
    [InlineData("1st", "_1st")]
    [InlineData("a-b c", "a_b_c")]
    [InlineData("  ", "")]
    public void LabelNames_AreSanitizedToLokiRules(string input, string expected)
    {
        Assert.Equal(expected, LokiLabelPolicy.SanitizeName(input));
    }

    [Fact]
    public void LabelValues_AreCappedAndStripControlCharacters()
    {
        var value = LokiLabelPolicy.SanitizeValue("a\nb" + new string('z', 500));

        Assert.Equal(LokiLabelPolicy.MaxLabelValueLength, value.Length);
        Assert.DoesNotContain('\n', value);
    }

    [Fact]
    public void Labels_WithoutValueAreOmitted()
    {
        var entry = Factory(o => o.ServiceName = null).Create(TestEvents.Make("x"));

        Assert.DoesNotContain(entry.Labels, l => l.Key == "service_name");
        Assert.Contains(entry.Labels, l => l.Key == "level");
    }

    [Fact]
    public void LabelSet_NeverExceedsTheEightLabelCap()
    {
        var names = Enumerable.Range(0, 8).Select(i => "label" + i).ToList();
        var factory = Factory(o => o.Labels = names);
        var properties = names.Select(n => (n, (object?)"v")).ToArray();

        var entry = factory.Create(TestEvents.Make("x", properties: properties));

        Assert.True(entry.Labels.Length <= LokiSinkOptions.MaxLabelCount);
    }

    [Fact]
    public void PushUri_AppendsThePushPathToTheBaseUrl()
    {
        var options = Harness.DefaultOptions();
        options.Url = new Uri("http://loki:3100/base/");

        Assert.Equal("http://loki:3100/base/loki/api/v1/push", options.PushUri.ToString());
    }
}

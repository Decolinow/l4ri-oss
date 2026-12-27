using Lari.AI.Observability.Logging.Redaction;
using Microsoft.Extensions.Configuration;
using System.Diagnostics.Metrics;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Xunit;

namespace Lari.AI.Observability.Logging.Tests;

public sealed class CapturingSink : ILogEventSink
{
    public List<LogEvent> Events { get; } = [];

    public void Emit(LogEvent logEvent) => Events.Add(logEvent);
}

public class RedactionTests
{
    private const string ValidCpf = "529.982.247-25";
    private const string ValidCpfDigits = "52998224725";
    private const string ValidCnpj = "11.222.333/0001-81";
    private const string ValidCnpjDigits = "11222333000181";
    private const string Jwt = "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.c2lnbmF0dXJl";

    private static readonly LogRedactor Redactor = new();

    private static IConfiguration Config(params (string Key, string Value)[] entries) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(entries.Select(e => new KeyValuePair<string, string?>(e.Key, e.Value)))
            .Build();

    private static (Logger Logger, CapturingSink Sink) CreateLogger(params (string Key, string Value)[] entries)
    {
        var sink = new CapturingSink();
        var logger = LariLoggingExtensions.CreateLariLogger(Config(entries), "tests", sinks => sinks.WriteTo.Sink(sink));
        return (logger, sink);
    }

    [Theory]
    [InlineData("contact maria@example.com today", "maria@example.com")]
    [InlineData("cpf " + ValidCpf + " found", ValidCpf)]
    [InlineData("cpf " + ValidCpfDigits + " found", ValidCpfDigits)]
    [InlineData("cpf 123.456.789-00 formatted but invalid checksum", "123.456.789-00")]
    [InlineData("cnpj " + ValidCnpj + " found", ValidCnpj)]
    [InlineData("cnpj " + ValidCnpjDigits + " found", ValidCnpjDigits)]
    [InlineData("call +55 11 91234-5678 now", "91234-5678")]
    [InlineData("call (11) 91234-5678 now", "91234-5678")]
    [InlineData("call 11 91234-5678 now", "91234-5678")]
    [InlineData("call 11912345678 now", "11912345678")]
    [InlineData("call 5511912345678 now", "5511912345678")]
    [InlineData("from 551187654321 received", "551187654321")]
    [InlineData("open https://wa.me/14155552671?text=x", "14155552671")]
    [InlineData("{\"wa_id\":\"14155552671\"}", "14155552671")]
    [InlineData("Authorization: Bearer abc.def-ghi", "abc.def-ghi")]
    [InlineData("authorization=Basic dXNlcjpwYXNz", "dXNlcjpwYXNz")]
    [InlineData("got Bearer abcDEF123456 back", "abcDEF123456")]
    [InlineData("Cookie: session=abc123; theme=dark", "session=abc123")]
    [InlineData("Set-Cookie: sid=zzz999; Path=/", "zzz999")]
    [InlineData("key sk-abcdefghijklmnopqrstuvwx used", "sk-abcdefghijklmnopqrstuvwx")]
    [InlineData("key sk-ant-api03-ABCDEFGHIJKLMNOP-qrstuv used", "ABCDEFGHIJKLMNOP")]
    [InlineData("key sb_secret_abcdef123456 used", "sb_secret_abcdef123456")]
    [InlineData("jwt " + Jwt + " used", Jwt)]
    [InlineData("password=hunter2 failed", "hunter2")]
    [InlineData("api_key: 'abc 123' failed", "abc 123")]
    [InlineData("client_secret=\"s3cr3t value\"", "s3cr3t value")]
    [InlineData("access_token=tok-123456", "tok-123456")]
    [InlineData("GET https://x.test/cb?access_token=tok123&page=2", "tok123")]
    [InlineData("GET https://x.test/cb?page=2&api-key=k123456", "k123456")]
    [InlineData("Host=db;Password=pa55w0rd;Port=1", "pa55w0rd")]
    [InlineData("GET /webhooks/whatsapp?hub.mode=subscribe&hub.verify_token=vt-9f2c71&hub.challenge=123", "vt-9f2c71")]
    [InlineData("GET /cb?verify_token=vt-9f2c71", "vt-9f2c71")]
    [InlineData("GET /cb?page=2&hub.signature=sg-4411", "sg-4411")]
    [InlineData("GET /cb?x_hub_signature=sg-4411&page=2", "sg-4411")]
    public void Scrub_MasksSecretsAndPii(string input, string leaked)
    {
        var result = Redactor.Scrub(input);

        Assert.DoesNotContain(leaked, result);
        Assert.Contains("[redacted", result);
    }

    [Theory]
    [InlineData("Processed 120 tokens in 35 ms")]
    [InlineData("tokens: 120, max_tokens=100")]
    [InlineData("GET /api/agents?max_tokens=100&hub.mode=subscribe")]
    [InlineData("order 12345678901 shipped")]
    [InlineData("invalid digits 12345678901234 is not a cnpj")]
    [InlineData("timestamp 2026-11-17T10:15:30Z took 12ms")]
    [InlineData("trace 4bf92f3577b34da6a3ce929d0e0e4736 span 00f067aa0ba902b7")]
    [InlineData("id 3f2504e0-4f89-11d3-9a0c-0305e82c3301 ok")]
    [InlineData("user at example dot com")]
    [InlineData("the task-runner finished the risk-assessment stage")]
    [InlineData("GET /api/agents?page=2&size=10 200")]
    [InlineData("Run 42 completed with outcome Succeeded")]
    [InlineData("ts 1763374530123456789 ns")]
    public void Scrub_LeavesOrdinaryTextUntouched(string input)
    {
        var result = Redactor.Scrub(input);

        Assert.Equal(input, result);
        Assert.Same(input, result);
    }

    [Fact]
    public void Scrub_UnformattedDocumentWithInvalidChecksum_IsKept()
    {
        Assert.Equal("doc 12345678900 here", Redactor.Scrub("doc 12345678900 here"));
    }

    [Fact]
    public void Scrub_ExtraPatternFromOptions_IsApplied()
    {
        var redactor = new LogRedactor(new RedactionOptions { PiiPatterns = { @"ACME-\d{4}" } });

        Assert.Equal("case [redacted] opened", redactor.Scrub("case ACME-1234 opened"));
    }

    [Theory]
    [InlineData("Authorization")]
    [InlineData("password")]
    [InlineData("Password")]
    [InlineData("ClientSecret")]
    [InlineData("api_key")]
    [InlineData("ApiKey")]
    [InlineData("access-token")]
    [InlineData("Cookie")]
    [InlineData("Set-Cookie")]
    [InlineData("ConnectionString")]
    public void IsDeniedProperty_MatchesDefaults(string name)
    {
        Assert.True(Redactor.IsDeniedProperty(name));
    }

    [Theory]
    [InlineData("UserId")]
    [InlineData("TraceId")]
    [InlineData("Tokens")]
    [InlineData("InputTokens")]
    [InlineData("CancellationToken")]
    [InlineData("tenant_id")]
    public void IsDeniedProperty_DoesNotMatchOrdinaryNames(string name)
    {
        Assert.False(Redactor.IsDeniedProperty(name));
    }

    [Fact]
    public void Pipeline_MasksDeniedPropertyBeforeSink()
    {
        var (logger, sink) = CreateLogger();

        logger.Information("Login for {User} with {Password}", "maria", "hunter2");

        var logged = Assert.Single(sink.Events);
        Assert.Equal("\"maria\"", logged.Properties["User"].ToString());
        Assert.Equal("\"[redacted]\"", logged.Properties["Password"].ToString());
        Assert.DoesNotContain("hunter2", logged.RenderMessage());
    }

    [Fact]
    public void Pipeline_ScrubsStringPropertyValuesAndRenderedMessage()
    {
        var (logger, sink) = CreateLogger();

        logger.Information("Sent to {Recipient}", "maria@example.com");

        var logged = Assert.Single(sink.Events);
        Assert.DoesNotContain("maria@example.com", logged.RenderMessage());
        Assert.DoesNotContain("maria@example.com", logged.Properties["Recipient"].ToString());
    }

    [Fact]
    public void Pipeline_ScrubsLiteralTextOfTheMessageTemplate()
    {
        var (logger, sink) = CreateLogger();
        var interpolated = "token=abc12345 call";

        logger.Information(interpolated.Replace("{", "{{"));

        var logged = Assert.Single(sink.Events);
        Assert.DoesNotContain("abc12345", logged.RenderMessage());
        Assert.DoesNotContain("abc12345", logged.MessageTemplate.Text);
    }

    [Fact]
    public void Pipeline_ScrubsUriPropertyQuery()
    {
        var (logger, sink) = CreateLogger();

        logger.Information("Calling {Url}", new Uri("https://x.test/cb?access_token=tok123&page=2"));

        var logged = Assert.Single(sink.Events);
        Assert.DoesNotContain("tok123", logged.Properties["Url"].ToString());
        Assert.Contains("page=2", logged.Properties["Url"].ToString());
    }

    [Fact]
    public void Pipeline_MasksNestedStructuresDictionariesAndSequences()
    {
        var (logger, sink) = CreateLogger();
        var payload = new
        {
            Name = "ok",
            Credentials = new { Password = "hunter2", Note = "write to maria@example.com" },
            Headers = new Dictionary<string, string> { ["Authorization"] = "Bearer zzz", ["Accept"] = "json" },
            Emails = new[] { "a@example.com", "plain" },
        };

        logger.Information("Payload {@Payload}", payload);

        var logged = Assert.Single(sink.Events);
        var text = logged.Properties["Payload"].ToString();
        Assert.DoesNotContain("hunter2", text);
        Assert.DoesNotContain("maria@example.com", text);
        Assert.DoesNotContain("zzz", text);
        Assert.DoesNotContain("a@example.com", text);
        Assert.Contains("ok", text);
        Assert.Contains("json", text);
        Assert.Contains("plain", text);
    }

    [Fact]
    public void Pipeline_ScrubsExceptionMessageStackAndInnerChain()
    {
        var (logger, sink) = CreateLogger();
        var inner = new InvalidOperationException("inner failed Authorization: Bearer innersecret123");
        var outer = new HttpRequestException("call https://x.test/p?api_key=k999888 failed", inner);

        logger.Error(outer, "Provider call failed");

        var logged = Assert.Single(sink.Events);
        var exception = Assert.IsType<RedactedException>(logged.Exception);
        Assert.Equal(typeof(HttpRequestException).FullName, exception.OriginalTypeName);
        Assert.DoesNotContain("k999888", exception.Message);
        Assert.DoesNotContain("k999888", exception.ToString());
        Assert.DoesNotContain("innersecret123", exception.ToString());
        Assert.NotNull(exception.InnerException);
        Assert.DoesNotContain("innersecret123", exception.InnerException!.Message);
    }

    [Fact]
    public void Pipeline_BearerTokenInsideQueryOfExceptionMessage_IsMasked()
    {
        var (logger, sink) = CreateLogger();

        logger.Error(
            new HttpRequestException("GET https://api.test/v1/items?token=Bearer%20abc123XYZ&limit=5 returned 401"),
            "Upstream failure");

        var logged = Assert.Single(sink.Events);
        Assert.DoesNotContain("abc123XYZ", logged.Exception!.Message);
        Assert.DoesNotContain("abc123XYZ", logged.Exception.ToString());
        Assert.Contains("limit=5", logged.Exception.Message);
    }

    [Fact]
    public void Pipeline_CleanExceptionIsForwardedUnchanged()
    {
        var (logger, sink) = CreateLogger();
        var exception = new InvalidOperationException("nothing sensitive");

        logger.Error(exception, "Failed");

        Assert.Same(exception, Assert.Single(sink.Events).Exception);
    }

    [Fact]
    public void Pipeline_OrdinaryEventIsForwardedUnchanged()
    {
        var (logger, sink) = CreateLogger();

        logger.Information("Run {RunId} completed in {Elapsed} ms", 42, 35);

        var logged = Assert.Single(sink.Events);
        Assert.Equal("Run 42 completed in 35 ms", logged.RenderMessage());
    }

    [Fact]
    public void Pipeline_AppliesToEverySinkAddedByTheHost()
    {
        var first = new CapturingSink();
        var second = new CapturingSink();
        using var logger = LariLoggingExtensions.CreateLariLogger(
            Config(),
            "tests",
            sinks => sinks.WriteTo.Sink(first).WriteTo.Sink(second));

        logger.Information("Mail {To}", "maria@example.com");

        Assert.DoesNotContain("maria@example.com", Assert.Single(first.Events).RenderMessage());
        Assert.DoesNotContain("maria@example.com", Assert.Single(second.Events).RenderMessage());
    }

    [Fact]
    public void Pipeline_DisabledWithJustification_PassesEventsThroughAndLogsOverrideOnce()
    {
        var (logger, sink) = CreateLogger(
            ("Logging:Redaction:Enabled", "false"),
            ("Logging:Redaction:Justification", "local debugging session only"));

        logger.Information("Mail {To}", "maria@example.com");

        Assert.Equal(2, sink.Events.Count);
        Assert.Contains("overridden", sink.Events[0].MessageTemplate.Text);
        Assert.DoesNotContain("maria@example.com", sink.Events[0].RenderMessage());
        Assert.Contains("maria@example.com", sink.Events[1].RenderMessage());
    }

    [Fact]
    public void Options_DisabledWithoutJustification_IsRejectedWithKeyName()
    {
        var ex = Assert.Throws<InvalidOperationException>(
            () => RedactionOptions.FromConfiguration(Config(("Logging:Redaction:Enabled", "false"))));

        Assert.Contains("Logging:Redaction:Justification", ex.Message);
    }

    [Fact]
    public void Options_RemovedPatternWithoutJustification_IsRejected()
    {
        Assert.Throws<InvalidOperationException>(
            () => RedactionOptions.FromConfiguration(Config(("Logging:Redaction:DisabledPatterns:0", "email"))));
    }

    [Fact]
    public void Options_AllowedPropertyWithoutJustification_IsRejected()
    {
        Assert.Throws<InvalidOperationException>(
            () => RedactionOptions.FromConfiguration(Config(("Logging:Redaction:AllowedProperties", "Token"))));
    }

    [Fact]
    public void Options_ShortJustification_IsRejected()
    {
        Assert.Throws<InvalidOperationException>(() => RedactionOptions.FromConfiguration(Config(
            ("Logging:Redaction:DisabledPatterns:0", "email"),
            ("Logging:Redaction:Justification", "because"))));
    }

    [Fact]
    public void Options_UnknownDisabledPattern_IsRejected()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => RedactionOptions.FromConfiguration(Config(
            ("Logging:Redaction:DisabledPatterns:0", "nope"),
            ("Logging:Redaction:Justification", "a long enough reason"))));

        Assert.Contains("nope", ex.Message);
    }

    [Fact]
    public void Options_InvalidCustomPattern_IsRejectedWithoutEchoingThePattern()
    {
        var ex = Assert.Throws<InvalidOperationException>(
            () => RedactionOptions.FromConfiguration(Config(("Logging:Redaction:PiiPatterns:0", "([unclosed"))));

        Assert.Contains("Logging:Redaction:PiiPatterns:0", ex.Message);
        Assert.DoesNotContain("unclosed", ex.Message);
    }

    [Fact]
    public void Options_DisabledPatternWithJustification_TurnsOffOnlyThatPattern()
    {
        var options = RedactionOptions.FromConfiguration(Config(
            ("Logging:Redaction:DisabledPatterns", "email"),
            ("Logging:Redaction:Justification", "support mailbox ids are public")));
        var redactor = new LogRedactor(options);

        Assert.Equal("mail maria@example.com", redactor.Scrub("mail maria@example.com"));
        Assert.Contains("[redacted", redactor.Scrub("password=abc12345"));
    }

    [Fact]
    public void Options_AllowedPropertyWithJustification_IsNotDenied()
    {
        var redactor = new LogRedactor(RedactionOptions.FromConfiguration(Config(
            ("Logging:Redaction:AllowedProperties:0", "SessionToken"),
            ("Logging:Redaction:Justification", "opaque public session label"))));

        Assert.False(redactor.IsDeniedProperty("SessionToken"));
        Assert.True(redactor.IsDeniedProperty("Password"));
    }

    [Fact]
    public void Options_ExtraDenyListNames_AreMasked()
    {
        var (logger, sink) = CreateLogger(("Logging:Redaction:PropertyDenyList", "Pin,CardNumber"));

        logger.Information("Pay {Pin} {CardNumber} {Amount}", "1234", "4111", 10);

        var logged = Assert.Single(sink.Events);
        Assert.Equal("\"[redacted]\"", logged.Properties["Pin"].ToString());
        Assert.Equal("\"[redacted]\"", logged.Properties["CardNumber"].ToString());
        Assert.Equal("10", logged.Properties["Amount"].ToString());
    }

    [Fact]
    public void Destructuring_LimitsDepthAndCollectionSize()
    {
        var (logger, sink) = CreateLogger();
        var deep = new { A = new { B = new { C = new { D = new { E = "deep-value" } } } } };

        logger.Information("Deep {@Value} {@Items}", deep, Enumerable.Range(0, 500).ToArray());

        var logged = Assert.Single(sink.Events);
        Assert.DoesNotContain("deep-value", logged.Properties["Value"].ToString());
        var items = Assert.IsType<SequenceValue>(logged.Properties["Items"]);
        Assert.True(items.Elements.Count <= LariLoggingExtensions.MaxCollectionCount + 1);
    }

    [Fact]
    public void RedactingSink_DropsEventWhenRedactionFails_InsteadOfForwardingOriginal()
    {
        var capture = new CapturingSink();
        var sink = new RedactingSink(capture, new LogRedactor());

        sink.Emit(null!);

        Assert.Empty(capture.Events);
    }

    private sealed class CanaryFaultException : Exception
    {
        public override string Message => throw new CanaryFaultException();
    }

    private sealed class FailureProbe : IDisposable
    {
        private readonly MeterListener _listener = new();

        public List<(long Value, string? ExceptionType, int TagCount)> Measurements { get; } = [];

        public FailureProbe()
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == "Lari.AI.Observability.Logging"
                    && instrument.Name == "lari.logs.redaction.failures")
                    listener.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                string? type = null;
                foreach (var tag in tags)
                    if (tag.Key == "exception.type") type = tag.Value as string;
                lock (Measurements) Measurements.Add((value, type, tags.Length));
            });
            _listener.Start();
        }

        public int Count
        {
            get { lock (Measurements) return Measurements.Count; }
        }

        public void Dispose() => _listener.Dispose();
    }

    private static LogEvent EventWithFaultyException(string canary) =>
        new(
            DateTimeOffset.UtcNow,
            LogEventLevel.Error,
            new CanaryFaultException(),
            new MessageTemplate($"boom {canary}", []),
            [new LogEventProperty("Value", new ScalarValue(canary))]);

    [Fact]
    public void RedactingSink_FailureIncrementsCounterWithTypeTagOnly_AndDoesNotLeak()
    {
        using var probe = new FailureProbe();
        var capture = new CapturingSink();
        var sink = new RedactingSink(capture, new LogRedactor());
        var selfLog = new StringWriter();
        Serilog.Debugging.SelfLog.Enable(selfLog);
        try
        {
            sink.Emit(EventWithFaultyException("sk-canary"));
            sink.Emit(EventWithFaultyException("sk-canary"));
        }
        finally
        {
            Serilog.Debugging.SelfLog.Disable();
        }

        Assert.Empty(capture.Events);
        Assert.Equal(2, probe.Count);
        var (value, type, tagCount) = probe.Measurements[0];
        Assert.Equal(1, value);
        Assert.Equal(nameof(CanaryFaultException), type);
        Assert.Equal(1, tagCount);

        var text = selfLog.ToString();
        Assert.DoesNotContain("sk-canary", text);
        Assert.Contains(nameof(CanaryFaultException), text);
        // At most one self-log line per minute.
        Assert.Single(text.Split(new[] { (char)13, (char)10 }, StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public void RedactingSink_NullEventIsReportedByItsOwnExceptionType()
    {
        using var probe = new FailureProbe();
        var sink = new RedactingSink(new CapturingSink(), new LogRedactor());

        sink.Emit(null!);

        Assert.Equal(nameof(ArgumentNullException), Assert.Single(probe.Measurements).ExceptionType);
    }

    [Fact]
    public void RedactingSink_SuccessDoesNotChangeTheCounter()
    {
        using var probe = new FailureProbe();
        var capture = new CapturingSink();
        var sink = new RedactingSink(capture, new LogRedactor());
        var template = new MessageTemplate("hello", []);

        sink.Emit(new LogEvent(DateTimeOffset.UtcNow, LogEventLevel.Information, null, template, []));

        Assert.Single(capture.Events);
        Assert.Equal(0, probe.Count);
    }

    [Fact]
    public void WriteToRedacted_RedactsForAHostBuiltLogger_AndCountsFailures()
    {
        using var probe = new FailureProbe();
        var capture = new CapturingSink();
        using var logger = new LoggerConfiguration()
            .MinimumLevel.Verbose()
            .WriteToRedacted(Config(), sinks => sinks.WriteTo.Sink(capture))
            .CreateLogger();

        logger.Information("Mail to {Address} {Password}", "maria@example.com", "hunter2");
        logger.Write(EventWithFaultyException("sk-canary"));

        var captured = Assert.Single(capture.Events);
        var rendered = captured.RenderMessage();
        Assert.DoesNotContain("maria@example.com", rendered);
        Assert.DoesNotContain("hunter2", rendered);
        Assert.DoesNotContain("hunter2", captured.Properties["Password"].ToString());
        Assert.Equal(1, probe.Count);
    }
}

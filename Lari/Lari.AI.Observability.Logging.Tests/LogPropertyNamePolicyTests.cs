using Lari.AI.Observability.Logging.Naming;
using Xunit;

namespace Lari.AI.Observability.Logging.Tests;

/// <summary>The snake case contract of the export sinks.</summary>
public class LogPropertyNamePolicyTests
{
    [Theory]
    [InlineData("RunId", "run_id")]
    [InlineData("TenantHash", "tenant_hash")]
    [InlineData("ErrorCode", "error_code")]
    [InlineData("SourceContext", "source_context")]
    [InlineData("CorrelationId", "correlation_id")]
    [InlineData("HTTPStatus", "http_status")]
    [InlineData("ElapsedMs", "elapsed_ms")]
    [InlineData("TraceId", "trace_id")]
    [InlineData("Agent", "agent")]
    [InlineData("runId", "run_id")]
    [InlineData("Http2Status", "http2_status")]
    [InlineData("URL", "url")]
    [InlineData("ID", "id")]
    public void PascalAndCamelCase_BecomeSnakeCase(string name, string expected) =>
        Assert.Equal(expected, LogPropertyNamePolicy.Apply(name));

    [Theory]
    [InlineData("tenant_id")]
    [InlineData("trace_id")]
    [InlineData("service.version")]
    [InlineData("deployment.environment")]
    [InlineData("level")]
    [InlineData("Already_Snake")]
    [InlineData("")]
    public void NamesThatAreAlreadySnakeDottedOrLowerCase_AreUnchanged(string name) =>
        Assert.Equal(name, LogPropertyNamePolicy.Apply(name));

    [Fact]
    public void TwoNamesThatMapToTheSameResult_KeepTheOneThatWasAlreadySnakeCase()
    {
        var map = LogPropertyNamePolicy.Map(["TenantId", "tenant_id", "RunId"], LogPropertyNames.SnakeCase);

        Assert.Null(map["TenantId"]);
        Assert.Equal("tenant_id", map["tenant_id"]);
        Assert.Equal("run_id", map["RunId"]);
    }

    [Fact]
    public void TwoConvertedNamesThatCollide_KeepTheFirst()
    {
        var map = LogPropertyNamePolicy.Map(["RunId", "runId"], LogPropertyNames.SnakeCase);

        Assert.Equal("run_id", map["RunId"]);
        Assert.Null(map["runId"]);
    }

    [Fact]
    public void Preserve_MapsEveryNameToItself()
    {
        var map = LogPropertyNamePolicy.Map(["TenantId", "tenant_id"], LogPropertyNames.Preserve);

        Assert.Equal("TenantId", map["TenantId"]);
        Assert.Equal("tenant_id", map["tenant_id"]);
    }

    [Theory]
    [InlineData(null, LogPropertyNames.SnakeCase)]
    [InlineData("", LogPropertyNames.SnakeCase)]
    [InlineData("SnakeCase", LogPropertyNames.SnakeCase)]
    [InlineData("snake_case", LogPropertyNames.SnakeCase)]
    [InlineData("preserve", LogPropertyNames.Preserve)]
    [InlineData(" Preserve ", LogPropertyNames.Preserve)]
    public void Parse_ReadsTheTwoModes(string? raw, LogPropertyNames expected) =>
        Assert.Equal(expected, LogPropertyNamesParser.Parse(raw, "Key"));

    [Fact]
    public void Parse_RejectsAnythingElseAndNamesTheKey()
    {
        var error = Assert.Throws<InvalidOperationException>(() => LogPropertyNamesParser.Parse("camel", "Logging:Loki:PropertyNames"));

        Assert.Contains("Logging:Loki:PropertyNames", error.Message);
    }
}

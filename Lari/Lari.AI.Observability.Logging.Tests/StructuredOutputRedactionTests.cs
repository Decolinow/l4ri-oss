using Microsoft.Extensions.Configuration;
using Serilog;
using Xunit;

namespace Lari.AI.Observability.Logging.Tests;

/// <summary>
/// The runtime logs the raw text of a final answer that violated the response schema as the structured
/// property <c>RawOutput</c>. That text goes through the same redaction as every other logged value.
/// </summary>
public sealed class StructuredOutputRedactionTests
{
    // The message template of InMemoryAgentRuntime when a final answer does not follow the response schema.
    private const string Template =
        "Run {RunId} of agent {AgentName} ended: the final answer does not follow the response schema ({Violation}). RawOutput={RawOutput}";

    [Fact]
    public void TheRawOutputPropertyIsRedactedLikeAnyOtherLoggedText()
    {
        var sink = new CapturingSink();
        using var logger = LariLoggingExtensions.CreateLariLogger(
            new ConfigurationBuilder().Build(), "tests", sinks => sinks.WriteTo.Sink(sink));

        logger.Warning(
            Template,
            Guid.NewGuid(),
            "Extractor",
            "$.label: not one of the allowed values.",
            "contact maria@example.com with key sk-abcdefghijklmnopqrstuvwx");

        var logged = Assert.Single(sink.Events);
        var rendered = logged.RenderMessage();
        var property = logged.Properties["RawOutput"].ToString();
        Assert.DoesNotContain("maria@example.com", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("maria@example.com", property, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-abcdefghijklmnopqrstuvwx", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-abcdefghijklmnopqrstuvwx", property, StringComparison.Ordinal);
        Assert.Contains("RawOutput=", rendered, StringComparison.Ordinal);
    }
}

using Lari.AI.Runtime.Agents.Execution.Cli;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

public sealed class CliDiagnosticScrubberTests
{
    private static readonly IReadOnlyDictionary<string, string> NoEnvironment = new Dictionary<string, string>();

    [Fact]
    public void AnEnvironmentValueOfEightCharactersOrMoreIsRedacted()
    {
        var environment = new Dictionary<string, string> { ["API_KEY"] = "abcdefgh1234", ["SHORT"] = "abc" };

        var text = CliDiagnosticScrubber.Scrub("failed with abcdefgh1234 and abc", environment);

        Assert.Equal("failed with [redacted] and abc", text);
    }

    [Fact]
    public void BearerTokensAndKeyPatternsAreRedacted()
    {
        var text = CliDiagnosticScrubber.Scrub("Authorization: Bearer abc.def-123 then sk-ant-api03-ZZZZ_9999 end", NoEnvironment);

        Assert.DoesNotContain("abc.def-123", text);
        Assert.DoesNotContain("ZZZZ_9999", text);
        Assert.Contains("[redacted]", text);
        Assert.EndsWith("end", text);
    }

    [Fact]
    public void OnlyTheLastCharactersAreKept()
    {
        var text = CliDiagnosticScrubber.Scrub(new string('a', 100) + "TAIL", NoEnvironment, maxCharacters: 10);

        Assert.Equal(10, text.Length);
        Assert.EndsWith("TAIL", text);
    }

    [Fact]
    public void ControlCharactersOtherThanNewlinesBecomeSpaces()
    {
        var text = CliDiagnosticScrubber.Scrub("a\u001b[31mb\tc\nd\r", NoEnvironment);

        Assert.Equal("a [31mb c\nd ", text);
    }

    [Fact]
    public void ASecretIsRedactedEvenWhenTheCapWouldHaveCutIt()
    {
        var environment = new Dictionary<string, string> { ["K"] = "supersecretvalue" };

        var text = CliDiagnosticScrubber.Scrub("xxxxxxxxxxxxxxxxxxxxsupersecretvalue", environment, maxCharacters: 20);

        Assert.DoesNotContain("secret", text);
    }
}

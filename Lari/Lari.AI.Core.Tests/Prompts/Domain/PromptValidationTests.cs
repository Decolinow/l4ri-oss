using Lari.AI.Core.Prompts.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Prompts.Domain;

public sealed class PromptValidationTests
{
    [Theory]
    [InlineData("agent.meeting-summary")]
    [InlineData("prompts.output_json")]
    [InlineData("workflow-v2")]
    public void EnsureValid_AcceptsCanonicalKeys(string key)
    {
        var exception = Record.Exception(() => PromptValidation.EnsureValid(
            new PromptDefinition { Key = key, Content = "Use evidence." }));

        Assert.Null(exception);
    }

    [Theory]
    [InlineData("Agent.MeetingSummary")]
    [InlineData("prompt key")]
    [InlineData("prompt:key")]
    public void EnsureValid_RejectsInvalidKeys(string key)
    {
        Assert.Throws<ArgumentException>(() => PromptValidation.EnsureValid(
            new PromptDefinition { Key = key, Content = "Use evidence." }));
    }

    [Fact]
    public void EnsureValid_RejectsEmptyContent()
    {
        Assert.Throws<ArgumentException>(() => PromptValidation.EnsureValid(
            new PromptDefinition { Key = "agent.empty", Content = " " }));
    }
}

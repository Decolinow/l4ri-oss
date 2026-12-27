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

public sealed class PromptValidationLimitsTests
{
    private static PromptDefinition Valid() => new() { Key = "agent.summary", Content = "Use evidence." };

    [Fact]
    public void APromptAtEveryLimit_IsAccepted()
    {
        var prompt = Valid() with
        {
            Key = new string('a', PromptValidation.MaxKeyCharacters),
            DisplayName = new string('d', PromptValidation.MaxDisplayNameCharacters),
            Description = new string('x', PromptValidation.MaxDescriptionCharacters),
            Tags = Enumerable.Range(0, PromptValidation.MaxTags).Select(i => "t" + i).ToArray(),
        };

        Assert.Null(Record.Exception(() => PromptValidation.EnsureValid(prompt)));
    }

    public static TheoryData<PromptDefinition> TooMuch() => new()
    {
        Valid() with { Key = new string('a', PromptValidation.MaxKeyCharacters + 1) },
        Valid() with { DisplayName = new string('d', PromptValidation.MaxDisplayNameCharacters + 1) },
        Valid() with { Description = new string('x', PromptValidation.MaxDescriptionCharacters + 1) },
        Valid() with { Tags = Enumerable.Range(0, PromptValidation.MaxTags + 1).Select(i => "t" + i).ToArray() },
        Valid() with { Tags = [new string('t', PromptValidation.MaxTagCharacters + 1)] },
        Valid() with { Tags = [""] },
    };

    [Theory]
    [MemberData(nameof(TooMuch))]
    public void APromptOverALimit_IsRefused(PromptDefinition prompt)
        => Assert.Throws<ArgumentException>(() => PromptValidation.EnsureValid(prompt));
}

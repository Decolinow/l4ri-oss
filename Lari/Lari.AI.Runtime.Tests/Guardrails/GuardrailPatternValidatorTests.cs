using Lari.AI.Runtime.Guardrails;
using Xunit;

namespace Lari.AI.Runtime.Tests.Guardrails;

public sealed class GuardrailPatternValidatorTests
{
    private static readonly GuardrailPatternValidator Validator = new();

    [Theory]
    [InlineData("", "pattern.empty")]
    [InlineData(@"(acme)\1", "pattern.backreference")]
    [InlineData(@"(?<n>acme)\k<n>", "pattern.backreference")]
    [InlineData("acme(?=x)", "pattern.lookaround")]
    [InlineData("acme(?!x)", "pattern.lookaround")]
    [InlineData("(?<=x)acme", "pattern.lookaround")]
    [InlineData("(?<!x)acme", "pattern.lookaround")]
    [InlineData("(?>acme)", "pattern.atomic")]
    [InlineData("(a)(?(1)b|c)", "pattern.conditional")]
    [InlineData("(?s)acme", "pattern.options")]
    [InlineData("acme{1001}", "pattern.repetition")]
    [InlineData("acme{2,5000}", "pattern.repetition")]
    [InlineData("acme(", "pattern.syntax")]
    [InlineData(".*", "pattern.matches_everything")]
    [InlineData(@"\w", "pattern.matches_everything")]
    public void A_dangerous_or_useless_expression_is_refused_with_its_reason(string pattern, string code)
    {
        var validation = Validator.Validate(pattern);

        Assert.False(validation.IsValid);
        Assert.Contains(validation.Errors, error => error.Code == code && error.Message.Length > 0);
    }

    [Fact]
    public void An_expression_longer_than_the_limit_is_refused()
        => Assert.Equal("pattern.too_long", Assert.Single(Validator.Validate(new string('x', 301)).Errors).Code);

    [Theory]
    [InlineData(@"\bprojeto aurora\b")]
    [InlineData(@"(?i)acme[\s-]?(corp|ltda)")]
    [InlineData(@"[(?=]{2}x")]
    [InlineData(@"\(\?=literal")]
    public void An_ordinary_expression_is_accepted(string pattern) => Assert.True(Validator.Validate(pattern).IsValid);

    [Theory]
    [InlineData("(a+)+$")]
    [InlineData("(a|a)*b")]
    [InlineData(@"(\w+\s?)*!!x")]
    [InlineData("a(.*z)?")]
    public void A_known_stalling_expression_is_refused_or_answers_without_timing_out(string pattern)
    {
        if (Validator.Validate(pattern).IsValid)
        {
            // Throws when the time limit of an evaluation is passed.
            _ = GuardrailPatternValidator.Compile(pattern).IsMatch(new string('a', 100_000) + "!");
        }
    }
}

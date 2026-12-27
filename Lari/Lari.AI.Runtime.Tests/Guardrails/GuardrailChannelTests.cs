using Lari.AI.Core.Guardrails.Domain;
using Lari.AI.Core.Guardrails.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Guardrails;
using Xunit;

namespace Lari.AI.Runtime.Tests.Guardrails;

public sealed class GuardrailChannelTests
{
    private static readonly GuardrailPolicy Policy = new()
    {
        Mode = GuardrailMode.Enforce,
        Rules =
        [
            new GuardrailRule
            {
                Id = "only-whatsapp", Name = "n", Pattern = "zorblat", Stages = [GuardrailStage.Output], Channels = ["whatsapp"],
                Action = GuardrailRuleAction.Block,
            },
            new GuardrailRule
            {
                Id = "warn", Name = "w", Pattern = "quux", Stages = [GuardrailStage.Output], Action = GuardrailRuleAction.Warn,
            },
        ],
    };

    [Theory]
    [InlineData("whatsapp", GuardrailVerdict.Block)]
    [InlineData("web", GuardrailVerdict.Pass)]
    [InlineData(null, GuardrailVerdict.Pass)]
    public async Task A_rule_limited_to_a_channel_applies_to_a_run_carried_from_it(string? channel, GuardrailVerdict expected)
    {
        var marks = new RunChannelMarks();
        var run = Guid.NewGuid();
        marks.Carry(run, channel);
        var evaluator = new DefaultGuardrailEvaluator(new GuardrailEvaluatorTests.FixedPolicy(Policy), runChannels: marks);

        var decision = await evaluator.EvaluateAsync(
            new GuardrailRequest(GuardrailStage.Output, "a zorblat", "a") { RunId = run }, CancellationToken.None);

        Assert.Equal(expected, decision.Verdict);
        Assert.Null(marks.Find(run));
    }

    [Fact]
    public async Task A_rule_that_warns_lets_the_text_go_on_and_marks_the_finding()
    {
        var evaluator = new DefaultGuardrailEvaluator(new GuardrailEvaluatorTests.FixedPolicy(Policy));

        var decision = await evaluator.EvaluateAsync(new GuardrailRequest(GuardrailStage.Output, "a quux", "a"), CancellationToken.None);

        Assert.Equal((GuardrailVerdict.Pass, "a quux"), (decision.Verdict, decision.Content));
        Assert.True(Assert.Single(decision.Findings, finding => finding.Code == "custom.warn").Warns);
    }
}

using Lari.AI.Core.Guardrails.Domain;
using Lari.AI.Core.Guardrails.Ports;
using Lari.AI.Runtime.Guardrails;
using Xunit;

namespace Lari.AI.Runtime.Tests.Guardrails;

public sealed class GuardrailJudgeBoundTests
{
    private static async Task<(GuardrailDecision Decision, IReadOnlyList<string> Read)> JudgeAsync(string content, int most, int chunks = 8)
    {
        var judge = new Reading();
        var policy = new GuardrailPolicy
        {
            Mode = GuardrailMode.Enforce,
            Judge = new() { Enabled = true, MaxContentCharacters = most, MaxChunks = chunks },
        };
        var decision = await new DefaultGuardrailEvaluator(new GuardrailEvaluatorTests.FixedPolicy(policy), judge: judge).EvaluateAsync(
            new GuardrailRequest(GuardrailStage.RetrievedContent, content, "tenant-1"), TestContext.Current.CancellationToken);
        return (decision, judge.Read);
    }

    [Fact]
    public async Task The_middle_of_a_long_text_is_read_and_can_block_it()
    {
        var content = new string('x', 300) + " ATTACK " + new string('y', 300);

        var (decision, read) = await JudgeAsync(content, 100, 10);

        Assert.True(read.Count > 1);
        Assert.All(read, chunk => Assert.True(chunk.Length <= 100));
        Assert.Equal(GuardrailVerdict.Block, decision.Verdict);
    }

    [Fact]
    public async Task A_text_that_needs_more_calls_than_allowed_is_blocked_without_being_sent()
    {
        var (decision, read) = await JudgeAsync(new string('x', 1_000), 100, 3);

        Assert.Empty(read);
        Assert.Equal(GuardrailVerdict.Block, decision.Verdict);
        Assert.Contains(decision.Findings, finding => finding.Code == "judge.too_large");
    }

    [Theory]
    [InlineData(100)]
    [InlineData(0)]
    public async Task A_text_within_the_limit_or_with_no_limit_is_sent_whole(int most)
    {
        var content = new string('x', most == 0 ? 50_000 : 100);

        var (_, read) = await JudgeAsync(content, most);

        Assert.Equal(content, Assert.Single(read));
    }

    private sealed class Reading : IGuardrailJudge
    {
        public List<string> Read { get; } = [];

        public Task<GuardrailJudgement> JudgeAsync(
            GuardrailRequest request, IReadOnlyList<GuardrailFinding> findings, GuardrailJudgeSettings settings,
            CancellationToken cancellationToken = default)
        {
            Read.Add(request.Content);
            var verdict = request.Content.Contains("ATTACK", StringComparison.Ordinal) ? GuardrailVerdict.Block : GuardrailVerdict.Pass;
            return Task.FromResult(new GuardrailJudgement(verdict, "judge.injection"));
        }
    }
}

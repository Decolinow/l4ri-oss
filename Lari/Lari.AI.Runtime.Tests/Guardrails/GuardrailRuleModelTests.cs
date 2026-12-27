using System.Text.Json;
using Lari.AI.Core.Guardrails.Domain;
using Xunit;

namespace Lari.AI.Runtime.Tests.Guardrails;

public sealed class GuardrailRuleModelTests
{
    [Fact]
    public void A_policy_with_rules_and_judge_guidance_survives_json()
    {
        var policy = new GuardrailPolicy
        {
            Mode = GuardrailMode.Enforce,
            Version = 7,
            AllowedPhrases = ["forgot my password"],
            Rules =
            [
                new GuardrailRule
                {
                    Id = "r1", Name = "Competitor", Kind = GuardrailRuleKind.Word, Pattern = "acme",
                    Stages = [GuardrailStage.Output], Agents = ["a1"], Channels = ["whatsapp"],
                    Action = GuardrailRuleAction.RequireApproval, Severity = GuardrailRuleSeverity.High,
                    Exceptions = ["acme road"], Enabled = false, Note = "why", Origin = GuardrailRuleOrigin.Imported,
                },
            ],
            Judge = new() { Guidance = ["refunds are fine"], Examples = [new() { Text = "hi", Expected = GuardrailVerdict.Pass }] },
        };

        var json = JsonSerializer.Serialize(policy);

        var read = JsonSerializer.Deserialize<GuardrailPolicy>(json)!;
        Assert.Equal(json, JsonSerializer.Serialize(read));
        Assert.Equal("acme road", Assert.Single(Assert.Single(read.Rules).Exceptions));
    }

    [Fact]
    public void A_policy_has_no_rules_and_no_version_unless_given()
    {
        var policy = new GuardrailPolicy();

        Assert.Empty(policy.Rules);
        Assert.Empty(policy.AllowedPhrases);
        Assert.Null(policy.Version);
    }
}

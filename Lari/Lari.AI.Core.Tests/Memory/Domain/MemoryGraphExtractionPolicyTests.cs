using Lari.AI.Core.Memory.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Memory.Domain;

public sealed class MemoryGraphExtractionPolicyTests
{
    [Fact]
    public void TheInheritPolicy_OverridesNothing()
    {
        var policy = MemoryGraphExtractionPolicy.Inherit;

        Assert.True(policy.IsDefault);
        Assert.Equal(MemoryGraphExtractionSwitch.Inherit, policy.Enabled);
        Assert.Null(policy.Provider);
        Assert.Null(policy.Model);
        Assert.Null(policy.VerificationProvider);
        Assert.Null(policy.VerificationModel);
        Assert.Null(policy.VerificationMode);
        Assert.Null(policy.MinConfidence);
    }

    [Theory]
    [InlineData("enabled")]
    [InlineData("provider")]
    [InlineData("model")]
    [InlineData("verificationProvider")]
    [InlineData("verificationModel")]
    [InlineData("mode")]
    [InlineData("confidence")]
    public void AnyChosenField_MakesThePolicyNonDefault(string field)
    {
        var policy = field switch
        {
            "enabled" => new MemoryGraphExtractionPolicy(Enabled: MemoryGraphExtractionSwitch.Off),
            "provider" => new MemoryGraphExtractionPolicy(Provider: "anthropic"),
            "model" => new MemoryGraphExtractionPolicy(Model: "m"),
            "verificationProvider" => new MemoryGraphExtractionPolicy(VerificationProvider: "google"),
            "verificationModel" => new MemoryGraphExtractionPolicy(VerificationModel: "m"),
            "mode" => new MemoryGraphExtractionPolicy(VerificationMode: MemoryGraphVerificationMode.Off),
            _ => new MemoryGraphExtractionPolicy(MinConfidence: 0)
        };

        Assert.False(policy.IsDefault);
    }

    [Fact]
    public void BlankNames_CountAsUnset()
    {
        Assert.True(new MemoryGraphExtractionPolicy(Provider: " ", Model: "", VerificationProvider: "\t").IsDefault);
    }

    [Fact]
    public void TheGovernancePolicy_CarriesTheChoicesOnlyWhenGiven()
    {
        var plain = MemoryGovernancePolicy.CreateDefault("t");
        var chosen = plain with { GraphExtraction = new MemoryGraphExtractionPolicy(Provider: "openai") };

        Assert.Null(plain.GraphExtraction);
        Assert.Equal("openai", chosen.GraphExtraction!.Provider);
    }
}

using Lari.AI.Core.Runs.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Runs.Domain;

public class RuntimeLimitsTests
{
    [Fact]
    public void Default_AppliesSpecMandatedTimeSpans()
    {
        // A TimeSpan can't be a compile-time constant record default, so the
        // 5 minute / 60 second §14.3 defaults are applied by RuntimeLimits.Default
        // rather than the primary constructor. Guard against that falling
        // back to TimeSpan.Zero ("no limit") if the property ever moves.
        var limits = RuntimeLimits.Default;

        Assert.Equal(TimeSpan.FromMinutes(5), limits.MaxExecutionDuration);
        Assert.Equal(TimeSpan.FromSeconds(60), limits.MaxIndividualToolDuration);
    }

    [Fact]
    public void ModelStreamIdleTimeout_DefaultsToFiveMinutes_ZeroMeansNoLimit_NegativeIsRejected()
    {
        Assert.Equal(TimeSpan.FromMinutes(5), RuntimeLimits.Default.ModelStreamIdleTimeout);
        Assert.Equal(TimeSpan.Zero, new RuntimeLimits(ModelStreamIdleTimeout: TimeSpan.Zero).ModelStreamIdleTimeout);
        Assert.Throws<ArgumentOutOfRangeException>(() => new RuntimeLimits(ModelStreamIdleTimeout: TimeSpan.FromSeconds(-1)));
    }

    [Fact]
    public void Constructor_NegativeCountLimit_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new RuntimeLimits(MaxIterations: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RuntimeLimits(MaxToolCalls: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RuntimeLimits(MaxDelegationDepth: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RuntimeLimits(MaxParallelToolCalls: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RuntimeLimits(MaxChildAgents: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RuntimeLimits(MaxAutoDelegationTargets: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RuntimeLimits(MaxContextCompactionRetries: -1));
    }

    [Fact]
    public void Constructor_NegativeDuration_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new RuntimeLimits(MaxExecutionDuration: TimeSpan.FromSeconds(-1)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new RuntimeLimits(MaxIndividualToolDuration: TimeSpan.FromMilliseconds(-1)));
    }

    [Fact]
    public void Constructor_ZeroDurations_AreAcceptedAsNoLimit()
    {
        var limits = new RuntimeLimits(MaxExecutionDuration: TimeSpan.Zero, MaxIndividualToolDuration: TimeSpan.Zero);

        Assert.Equal(TimeSpan.Zero, limits.MaxExecutionDuration);
        Assert.Equal(TimeSpan.Zero, limits.MaxIndividualToolDuration);
    }

    [Fact]
    public void ParameterlessConstruction_EqualsDefault_NotUnlimited()
    {
        Assert.Equal(RuntimeLimits.Default, new RuntimeLimits());
        Assert.Equal(TimeSpan.FromMinutes(5), new RuntimeLimits().MaxExecutionDuration);
        Assert.Equal(TimeSpan.FromSeconds(60), new RuntimeLimits().MaxIndividualToolDuration);
        Assert.Equal(TimeSpan.FromMinutes(5), new RuntimeLimits().ModelStreamIdleTimeout);
    }

    [Fact]
    public void AnOmittedDuration_KeepsItsDefault_ExplicitZeroIsTheOnlyWayToNoLimit()
    {
        var capped = new RuntimeLimits(MaxIterations: 3);
        Assert.Equal(3, capped.MaxIterations);
        Assert.Equal(RuntimeLimits.DefaultMaxExecutionDuration, capped.MaxExecutionDuration);

        var oneUnlimited = new RuntimeLimits(MaxExecutionDuration: TimeSpan.Zero);
        Assert.Equal(TimeSpan.Zero, oneUnlimited.MaxExecutionDuration);
        Assert.Equal(TimeSpan.FromSeconds(60), oneUnlimited.MaxIndividualToolDuration);
        Assert.Equal(TimeSpan.FromMinutes(5), oneUnlimited.ModelStreamIdleTimeout);
        Assert.Equal(TimeSpan.Zero, (RuntimeLimits.Default with { MaxIndividualToolDuration = TimeSpan.Zero }).MaxIndividualToolDuration);
    }

    [Fact]
    public void WithExpression_AppliesTheSameValidationAsTheConstructor()
    {
        var limits = RuntimeLimits.Default;

        Assert.Throws<ArgumentOutOfRangeException>(() => limits with { MaxIterations = -1 });
        Assert.Throws<ArgumentOutOfRangeException>(() => limits with { MaxExecutionDuration = TimeSpan.FromSeconds(-1) });
        Assert.Throws<ArgumentOutOfRangeException>(() => limits with { ModelStreamIdleTimeout = TimeSpan.FromSeconds(-1) });
        Assert.Throws<ArgumentOutOfRangeException>(() => limits with { MaxPausedTranscriptBytes = 0 });
        Assert.Equal(0, (limits with { MaxToolCalls = 0 }).MaxToolCalls);
    }

    [Fact]
    public void Default_AppliesSpecMandatedCountLimits()
    {
        var limits = RuntimeLimits.Default;

        Assert.Equal(8, limits.MaxIterations);
        Assert.Equal(16, limits.MaxToolCalls);
        Assert.Equal(3, limits.MaxDelegationDepth);
        Assert.Equal(4, limits.MaxParallelToolCalls);
        Assert.Equal(8, limits.MaxChildAgents);
    }
}

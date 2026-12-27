using Lari.AI.Core.Home.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Home;

public sealed class HomeDefaultsTests
{
    [Fact]
    public void Options_HaveTheExpectedDefaults()
    {
        var options = new HomeOptions();

        Assert.Equal(20, options.DefaultLimits.ActionsPerUserPerMinute);
        Assert.Equal(TimeSpan.FromSeconds(2), options.DefaultLimits.MinEntityActionInterval);
        Assert.Equal(5, options.DefaultLimits.ApprovalRequestsPerUserPerHour);
        Assert.Equal(4, options.DefaultLimits.LoopThreshold);
        Assert.Equal(200, options.DefaultLimits.MaxListedEntities);
        Assert.Equal(TimeSpan.FromSeconds(30), options.ConfirmationLifetime);
        Assert.Equal(TimeSpan.FromDays(180), options.AuditRetention);
        Assert.Empty(options.DefaultLimits.Validate());
    }

    [Fact]
    public void Limits_OutsideTheRange_AreNamed()
        => Assert.Equal([nameof(HomeLimits.ActionsPerUserPerMinute)], new HomeLimits { ActionsPerUserPerMinute = 121 }.Validate());

    [Fact]
    public void UnrecognizedVoice_IsAGuestWithLowRiskOnly()
    {
        var actor = HomeActor.ForUnrecognizedVoice("t", HomeChannel.Alexa);

        Assert.Equal(HomeProfile.Guest, actor.Profile);
        Assert.Null(actor.UserId);
        Assert.Equal(HomeRiskClass.Low, actor.MaxRisk);
    }

    [Theory]
    [InlineData("entity_id")]
    [InlineData("area_id")]
    public void ServiceCall_RefusesOtherTargets(string key)
        => Assert.Throws<ArgumentException>(() => new HomeServiceCall("light.a", "turn_on", new Dictionary<string, object?> { [key] = "x" }));

    [Fact]
    public void ServiceCall_ToggleIsNotRepeatable()
        => Assert.False(new HomeServiceCall("light.a", "toggle").IsRepeatable);
}

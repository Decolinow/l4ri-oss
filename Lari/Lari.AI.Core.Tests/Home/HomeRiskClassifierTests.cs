using Lari.AI.Core.Home.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Home;

public sealed class HomeRiskClassifierTests
{
    [Theory]
    [InlineData("light", null, "turn_on", HomeRiskClass.Low)]
    [InlineData("switch", "outlet", "toggle", HomeRiskClass.Medium)]
    [InlineData("fan", null, "set_percentage", HomeRiskClass.Low)]
    [InlineData("media_player", "tv", "volume_set", HomeRiskClass.Low)]
    [InlineData("scene", null, "turn_on", HomeRiskClass.Low)]
    [InlineData("climate", null, "set_temperature", HomeRiskClass.Medium)]
    [InlineData("cover", "blind", "open_cover", HomeRiskClass.Medium)]
    [InlineData("vacuum", null, "start", HomeRiskClass.Medium)]
    [InlineData("water_heater", null, "set_temperature", HomeRiskClass.Medium)]
    [InlineData("humidifier", null, "turn_on", HomeRiskClass.Medium)]
    [InlineData("lock", null, "lock", HomeRiskClass.Medium)]
    [InlineData("lock", null, "unlock", HomeRiskClass.High)]
    [InlineData("lock", null, "open", HomeRiskClass.High)]
    [InlineData("cover", "garage", "open_cover", HomeRiskClass.High)]
    [InlineData("cover", "gate", "close_cover", HomeRiskClass.High)]
    [InlineData("cover", "door", "open_cover", HomeRiskClass.High)]
    [InlineData("cover", null, "open_cover", HomeRiskClass.High)]
    [InlineData("alarm_control_panel", null, "alarm_disarm", HomeRiskClass.High)]
    [InlineData("camera", null, "turn_off", HomeRiskClass.High)]
    [InlineData("siren", null, "turn_on", HomeRiskClass.High)]
    [InlineData("valve", null, "open_valve", HomeRiskClass.High)]
    [InlineData("script", null, "turn_on", HomeRiskClass.High)]
    [InlineData("automation", null, "trigger", HomeRiskClass.High)]
    [InlineData("button", null, "press", HomeRiskClass.High)]
    [InlineData("scene", null, "apply", HomeRiskClass.High)]
    [InlineData("light", null, "something_new", HomeRiskClass.High)]
    [InlineData("homeassistant", null, "turn_on", HomeRiskClass.High)]
    public void Classify_FollowsTheTable(string domain, string? deviceClass, string action, HomeRiskClass expected)
        => Assert.Equal(expected, HomeRiskClassifier.Classify(domain, deviceClass, action));

    [Theory]
    [InlineData("sensor", null, HomeRiskClass.Read)]
    [InlineData("air_quality", null, HomeRiskClass.Read)]
    [InlineData("sensor", "humidity", HomeRiskClass.Read)]
    [InlineData("sensor", "temperature", HomeRiskClass.Read)]
    [InlineData("binary_sensor", "moisture", HomeRiskClass.Read)]
    [InlineData("light", null, HomeRiskClass.Low)]
    [InlineData("climate", null, HomeRiskClass.Medium)]
    [InlineData("lock", null, HomeRiskClass.High)]
    [InlineData("cover", "garage", HomeRiskClass.High)]
    [InlineData("unknown", null, HomeRiskClass.High)]
    public void ClassifyEntity_GivesTheMostDangerousClass(string domain, string? deviceClass, HomeRiskClass expected)
        => Assert.Equal(expected, HomeRiskClassifier.ClassifyEntity(domain, deviceClass));

    [Fact]
    public void Raise_OnlyGoesUp()
    {
        Assert.Equal(HomeRiskClass.High, HomeRiskRules.Raise(HomeRiskClass.Low, HomeRiskClass.High));
        Assert.Equal(HomeRiskClass.Medium, HomeRiskRules.Raise(HomeRiskClass.Medium, HomeRiskClass.Low));
        Assert.Equal(HomeRiskClass.Low, HomeRiskRules.Raise(HomeRiskClass.Low, null));
    }

    [Fact]
    public void HighRisk_NeedsAConsoleApproval()
        => Assert.Equal(HomeConfirmation.ConsoleApproval, HomeRiskRules.ConfirmationFor(HomeRiskClass.High));

    [Theory]
    [InlineData("switch", HomeRiskClass.Medium, HomeRiskClass.Low, HomeRiskClass.Low)]
    [InlineData("switch", HomeRiskClass.High, HomeRiskClass.Low, HomeRiskClass.High)]
    [InlineData("climate", HomeRiskClass.Medium, HomeRiskClass.Low, HomeRiskClass.Medium)]
    [InlineData("switch", HomeRiskClass.Medium, null, HomeRiskClass.Medium)]
    public void OnlyASwitchCanBeMarkedDown(string domain, HomeRiskClass classified, HomeRiskClass? marked, HomeRiskClass expected)
        => Assert.Equal(expected, HomeRiskRules.Apply(domain, classified, marked));

    [Theory]
    [InlineData("http://evil.example/?d=1", false)]
    [InlineData("//evil.example/a.mp3", false)]
    [InlineData("media-source://media_source/local/a.mp3", true)]
    public void MediaNeverComesFromAnAddress(string id, bool allowed)
    {
        var data = new Dictionary<string, object?> { ["media_content_id"] = id };

        var error = Record.Exception(() => new HomeServiceCall("media_player.sala", "play_media", data));

        Assert.Equal(allowed, error is null);
    }

    [Theory]
    [InlineData("calendar", true)]
    [InlineData("notify", true)]
    [InlineData("geo_location", true)]
    [InlineData("Calendar", true)]
    [InlineData("light", false)]
    [InlineData("lock", false)]
    [InlineData("scene", false)]
    public void CalendarsMessagesAndMapAlertsAreOnlyRead(string domain, bool expected)
        => Assert.Equal(expected, HomeRiskClassifier.IsReadOnlyByDefault(domain));

    // Scenes are judged by this class, so it must not drop for a domain that is only read.
    [Theory]
    [InlineData("calendar")]
    [InlineData("notify")]
    [InlineData("geo_location")]
    public void ADomainThatIsOnlyReadStillCountsAsHighInsideAScene(string domain)
        => Assert.Equal(HomeRiskClass.High, HomeRiskClassifier.ClassifyEntity(domain, null));
}

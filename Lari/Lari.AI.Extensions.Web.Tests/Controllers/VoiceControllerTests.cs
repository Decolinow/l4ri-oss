using System.Security.Claims;
using System.Text;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.UserMedia.Domain;
using Lari.AI.Core.Voice.Domain;
using Lari.AI.Core.Voice.Ports;
using Lari.AI.Api.Hubs;
using Lari.AI.Runtime.Voice;
using Lari.AI.Storage.Application;
using Lari.AI.Storage.Ports;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Primitives;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

public sealed class VoiceControllerTests
{
    private readonly InMemoryVoiceSettingsStore _settings = new();
    private readonly InMemoryVoiceActivityStore _activity = new();
    private readonly Mock<IVoiceInputService> _input = new();

    [Fact]
    public async Task NothingIsTranscribedBeforeTheCallerAcceptsTheNotice()
    {
        var result = await Controller().Transcribe(TestContext.Current.CancellationToken);

        Assert.Equal(409, Assert.IsType<ConflictObjectResult>(result).StatusCode);
        _input.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ARefusalAnswersWithItsStatusAndNumbers()
    {
        var token = TestContext.Current.CancellationToken;
        var controller = Controller();
        await controller.AcceptConsent(new VoiceController.ConsentRequest(VoiceController.ConsentVersion), token);
        _input.Setup(service => service.TranscribeAsync(It.Is<VoiceInputRequest>(request => request.UserId == "u" && request.TenantId == "t"), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new VoiceRefusedException(VoiceRefusalReason.AudioTooLong, "too long") { Limit = 120, Actual = 130 });

        var result = Assert.IsType<ObjectResult>(await controller.Transcribe(token));

        Assert.Equal(413, result.StatusCode);
        Assert.Contains("limit = 120, actual = 130", result.Value!.ToString());
    }

    [Fact]
    public async Task ValuesOutOfRangeAreNotSaved()
    {
        var token = TestContext.Current.CancellationToken;

        var limits = await Controller().SaveSettings(
            new VoiceController.TenantVoiceSettings(new VoiceLimitsOptions { AudioRetentionDays = 31 }, null), token);
        var preferences = await Controller().SavePreferences(new VoicePreferences { Speed = 3 }, token);

        Assert.IsType<BadRequestObjectResult>(limits);
        Assert.IsType<BadRequestObjectResult>(preferences);
        Assert.Null(await _settings.GetLimitsAsync("t", token));
        Assert.Null(await _settings.GetPreferencesAsync("t", "u", token));
    }

    [Fact]
    public async Task TheLimitsRouteGivesTheRecordingLimitsOfTheTenant()
    {
        var token = TestContext.Current.CancellationToken;

        var defaults = Assert.IsType<OkObjectResult>(await Controller().GetLimits(token));
        await _settings.SaveLimitsAsync("t", new VoiceLimitsOptions { MaxMessageSeconds = 30, MaxMessageBytes = 2048 * 1024 }, token);
        var saved = Assert.IsType<OkObjectResult>(await Controller().GetLimits(token));

        Assert.Contains("maxMessageSeconds = 120, maxMessageBytes = 10485760", defaults.Value!.ToString());
        Assert.Contains("maxMessageSeconds = 30, maxMessageBytes = 2097152", saved.Value!.ToString());
        Assert.IsType<NotFoundObjectResult>(await new VoiceController().GetLimits(token));
    }

    [Fact]
    public void TheHistoryTellsASpokenMessageFromATypedOne()
    {
        var typed = new ChatMessageRecord(Guid.NewGuid(), Guid.NewGuid(), ChatRole.User, DateTimeOffset.UnixEpoch);
        var spoken = typed with
        {
            Metadata = new() { [ChatMessageKinds.InputOriginKey] = "1", [ChatMessageKinds.VoiceAudioIdKey] = "m1" },
        };

        Assert.Equal((null, null), (SessionMessageWire.InputOriginOf(typed), SessionMessageWire.VoiceAudioIdOf(typed)));
        Assert.Equal((1, "m1"), (SessionMessageWire.InputOriginOf(spoken), SessionMessageWire.VoiceAudioIdOf(spoken)));
    }

    [Fact]
    public async Task TheArchiveStoresTheAudioAsTheOwnersMediaWithItsRetention()
    {
        var media = new Mock<IUserMediaStore>();
        UserMediaPutRequest? put = null;
        media.Setup(store => store.PutAsync("t", "u", It.IsAny<UserMediaPutRequest>(), It.IsAny<Stream>(), It.IsAny<CancellationToken>()))
            .Callback((string _, string _, UserMediaPutRequest request, Stream _, CancellationToken _) => put = request)
            .ReturnsAsync(new UserMediaRecord(
                "m1", "t", "u", "key", "audio/webm", 2, "hash", "voice-message",
                DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, UserMediaState.Available));

        var id = await new UserMediaVoiceAudioArchive(media.Object)
            .SaveAsync("t", "u", [1, 2], "audio/webm", "voice-message", "s", 7, TestContext.Current.CancellationToken);

        Assert.Equal("m1", id);
        Assert.Equal((TimeSpan.FromDays(7), 2L, "s"), (put!.Retention, put.SizeBytes, put.SessionId));
    }

    [Fact]
    public async Task TheSettingsGiveTheUseOfTodayPerPersonWithTheHeaviestFirst()
    {
        var token = TestContext.Current.CancellationToken;
        var today = SpendCalendar.DayOf(DateTimeOffset.UtcNow);
        await _activity.TryAddSecondsAsync("t", "ana", today, 30, 600, token);
        await _activity.TryAddSecondsAsync("t", "bia", today, 90, 600, token);
        await _activity.TryAddSecondsAsync("other", "caio", today, 60, 600, token);

        var result = Assert.IsType<OkObjectResult>(await Controller().GetSettings(token));

        var usage = System.Text.Json.JsonSerializer.SerializeToElement(result.Value).GetProperty("usageToday");
        Assert.Equal(120, usage.GetProperty("seconds").GetInt64());
        Assert.Equal(
            ["bia:90", "ana:30"],
            usage.GetProperty("byPerson").EnumerateArray()
                .Select(person => $"{person.GetProperty("userId").GetString()}:{person.GetProperty("seconds").GetInt64()}"));
    }

    private VoiceController Controller()
    {
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(LariClaimTypes.TenantId, "t"), new Claim(ClaimTypes.NameIdentifier, "u")], "test")),
        };
        var audio = new MemoryStream(Encoding.ASCII.GetBytes("audio"));
        var files = new FormFileCollection
        {
            new FormFile(audio, 0, audio.Length, "file", "a.webm") { Headers = new HeaderDictionary(), ContentType = "audio/webm" },
        };
        context.Request.ContentType = "multipart/form-data; boundary=x";
        context.Request.Form = new FormCollection(new Dictionary<string, StringValues>(), files);
        return new VoiceController(_input.Object, _settings, _activity)
        {
            ControllerContext = new ControllerContext { HttpContext = context },
        };
    }
}

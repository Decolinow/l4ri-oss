using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Voice.Domain;
using Lari.AI.Core.Voice.Ports;
using Lari.AI.Runtime.Voice;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Voice;

public class VoiceReplyServiceTests
{
    private sealed class FakeSpeech : ISpeechSynthesisClient
    {
        public List<SpeechSynthesisRequest> Requests { get; } = [];

        public int? DurationSeconds { get; init; }

        public Task<SpeechSynthesisResult> SynthesizeAsync(SpeechSynthesisRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(new SpeechSynthesisResult(string.Empty, "audio/wav", "local-speech", Content: [1], DurationSeconds: DurationSeconds));
        }
    }

    private static VoiceReplyService Service(
        ISpeechSynthesisClient? client, IVoiceSettingsStore? settings = null, IVoiceActivityStore? activity = null)
    {
        var provider = new Mock<ISpeechSynthesisClientProvider>();
        provider.Setup(p => p.GetClientAsync(VoiceEngineOptions.LocalModuleName, "t", It.IsAny<CancellationToken>()))
            .ReturnsAsync(client);
        return new VoiceReplyService(provider.Object, settings, activity: activity);
    }

    private static async Task<List<VoiceReplySegment>> ReadAsync(VoiceReplyService service, string text)
    {
        var segments = new List<VoiceReplySegment>();
        await foreach (var segment in service.SynthesizeAsync(new VoiceReplyRequest("t", "u", text), TestContext.Current.CancellationToken))
            segments.Add(segment);
        return segments;
    }

    [Fact]
    public async Task SpeaksSentencesInOrderWithTheDefaultVoice()
    {
        var speech = new FakeSpeech();

        var segments = await ReadAsync(Service(speech), "Um. Dois.");

        Assert.Equal(["Um.", "Dois."], segments.Select(s => s.Text));
        Assert.Equal([false, true], segments.Select(s => s.IsLast));
        Assert.All(segments, s => Assert.True(s.ProcessedLocally && !s.RestNotRead));
        Assert.All(speech.Requests, r => Assert.Equal(("pf_dora", "pt"), (r.VoiceProfileId, r.LanguageCode)));
    }

    [Fact]
    public async Task StopsAtTheSpokenLimitAndSaysSo()
    {
        var settings = new Mock<IVoiceSettingsStore>();
        settings.Setup(s => s.GetLimitsAsync("t", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VoiceLimitsOptions { MaxSpokenCharacters = 200 });
        var sentence = new string('a', 120) + ".";

        var segment = Assert.Single(await ReadAsync(Service(new FakeSpeech(), settings.Object), $"{sentence} {sentence}"));

        Assert.True(segment.RestNotRead);
        Assert.True(segment.IsLast);
    }

    [Fact]
    public async Task CancellingStopsTheSynthesis()
    {
        var speech = new FakeSpeech();
        using var stop = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in Service(speech).SynthesizeAsync(new VoiceReplyRequest("t", "u", "Um. Dois."), stop.Token))
                await stop.CancelAsync();
        });

        Assert.Single(speech.Requests);
    }

    private static Mock<IVoiceSettingsStore> OneMinuteADay()
    {
        var settings = new Mock<IVoiceSettingsStore>();
        settings.Setup(s => s.GetLimitsAsync("t", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VoiceLimitsOptions { DailyMinutesPerUser = 1 });
        return settings;
    }

    private static Task<long> UsedTodayAsync(IVoiceActivityStore activity)
        => activity.GetSecondsAsync("t", "u", Lari.AI.Core.Billing.Domain.SpendCalendar.DayOf(DateTimeOffset.UtcNow), TestContext.Current.CancellationToken);

    [Fact]
    public async Task CountsTheSpokenTimeInTheDay()
    {
        var activity = new InMemoryVoiceActivityStore();

        await ReadAsync(Service(new FakeSpeech(), activity: activity), "Um. Dois.");

        Assert.Equal(1, await UsedTodayAsync(activity));
    }

    [Fact]
    public async Task RefusesWithoutCallingTheEngineWhenTheDayIsFull()
    {
        var activity = new InMemoryVoiceActivityStore();
        await activity.TryAddSecondsAsync(
            "t", "u", Lari.AI.Core.Billing.Domain.SpendCalendar.DayOf(DateTimeOffset.UtcNow), 60, 60, TestContext.Current.CancellationToken);
        var speech = new FakeSpeech();

        var refusal = await Assert.ThrowsAsync<VoiceRefusedException>(
            () => ReadAsync(Service(speech, OneMinuteADay().Object, activity), "Oi."));

        Assert.Equal(VoiceRefusalReason.DailyMinutesExhausted, refusal.Reason);
        Assert.Empty(speech.Requests);
    }

    [Fact]
    public async Task RefusesAudioLongerThanWhatIsLeftAndGivesTheReservationBack()
    {
        var activity = new InMemoryVoiceActivityStore();
        var speech = new FakeSpeech { DurationSeconds = 90 };

        await Assert.ThrowsAsync<VoiceRefusedException>(
            () => ReadAsync(Service(speech, OneMinuteADay().Object, activity), "Oi."));

        Assert.Equal(0, await UsedTodayAsync(activity));
    }

    [Fact]
    public async Task RefusesWhenThereIsNoEngine()
    {
        var refusal = await Assert.ThrowsAsync<VoiceRefusedException>(() => ReadAsync(Service(null), "Oi."));

        Assert.Equal(VoiceRefusalReason.EngineUnavailable, refusal.Reason);
    }
}

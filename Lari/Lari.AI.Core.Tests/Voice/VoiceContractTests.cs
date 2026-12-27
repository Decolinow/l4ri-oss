using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Voice.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Voice;

public sealed class VoiceContractTests
{
    [Fact]
    public void Limits_HaveTheAgreedDefaults_AndTheyAreValid()
    {
        var limits = new VoiceLimitsOptions();

        Assert.Equal(120, limits.MaxMessageSeconds);
        Assert.Equal(10 * 1024 * 1024, limits.MaxMessageBytes);
        Assert.Equal(60, limits.MaxUtteranceSeconds);
        Assert.Equal(600, limits.EndOfSpeechSilenceMilliseconds);
        Assert.Equal(60, limits.DailyMinutesPerUser);
        Assert.Equal(3000, limits.MaxSpokenCharacters);
        Assert.Equal(7, limits.AudioRetentionDays);
        Assert.Equal(30, limits.ConversationSessionMinutes);
        Assert.Equal(120, limits.ConversationIdleSeconds);
        Assert.Equal(300, limits.MaxChannelNoteSeconds);
        Assert.False(limits.StoreConversationAudio);
        Assert.Empty(limits.Validate());
    }

    [Fact]
    public void Limits_OutOfRange_AreReportedOnePerValue()
    {
        var limits = new VoiceLimitsOptions { MaxMessageSeconds = 601, EndOfSpeechSilenceMilliseconds = 299, DailyMinutesPerUser = -1 };

        var errors = limits.Validate();

        Assert.Equal(3, errors.Count);
        Assert.Contains(errors, error => error.Contains("between 10 and 600", StringComparison.Ordinal));
    }

    [Fact]
    public void Preferences_DefaultToBrazilianPortuguese_WithNothingAutomatic()
    {
        var preferences = new VoicePreferences();

        Assert.Equal("pt-BR", preferences.Language);
        Assert.Equal("pt", preferences.LanguageCode);
        Assert.Equal("pf_dora", preferences.VoiceId);
        Assert.Equal(1.0, preferences.Speed);
        Assert.False(preferences.ReadRepliesAloud);
        Assert.False(preferences.SendWithoutReview);
        Assert.False(preferences.ReplyWithAudioOnChannels);
        Assert.Empty(preferences.Validate());
        Assert.Null((preferences with { Language = null }).LanguageCode);
    }

    [Theory]
    [InlineData(0.7)]
    [InlineData(1.6)]
    [InlineData(double.NaN)]
    public void Preferences_RefuseASpeedOutOfRange(double speed)
        => Assert.Single(new VoicePreferences { Speed = speed }.Validate());

    [Fact]
    public void Engines_DefaultToTheLocalModule()
    {
        var engines = new VoiceEngineOptions();

        Assert.Equal("local-speech", engines.TranscriptionModule);
        Assert.Equal("local-speech", engines.SpeechModule);
    }

    [Fact]
    public void ARunRequest_IsTypedUnlessSaidOtherwise()
    {
        var request = new AgentRunRequest(new AgentId(Guid.NewGuid()), "hello") { TenantId = "tenant" };

        Assert.Equal(InputOrigin.Typed, request.InputOrigin);
    }

    [Theory]
    [InlineData(InputOrigin.Typed, false)]
    [InlineData(InputOrigin.VoiceTranscript, true)]
    [InlineData(InputOrigin.ChannelVoiceNote, true)]
    [InlineData((InputOrigin)99, true)]
    public void OnlyTypedTextIsNotVoice(InputOrigin origin, bool voice)
        => Assert.Equal(voice, origin.IsVoice());

    [Theory]
    [InlineData(InputOrigin.Typed, "m1", InputOrigin.VoiceTranscript)]
    [InlineData(InputOrigin.Typed, " ", InputOrigin.Typed)]
    [InlineData(InputOrigin.Typed, null, InputOrigin.Typed)]
    [InlineData(InputOrigin.ChannelVoiceNote, "m1", InputOrigin.ChannelVoiceNote)]
    public void NamingARecordingNeverLeavesTheTextTyped(InputOrigin claimed, string? audioId, InputOrigin expected)
        => Assert.Equal(expected, claimed.WithAudio(audioId));

    [Theory]
    [InlineData(VoiceInputKind.Message, InputOrigin.VoiceTranscript)]
    [InlineData(VoiceInputKind.ConversationUtterance, InputOrigin.VoiceTranscript)]
    [InlineData(VoiceInputKind.ChannelNote, InputOrigin.ChannelVoiceNote)]
    public void AudioNeverBecomesTypedText(VoiceInputKind kind, InputOrigin origin)
        => Assert.Equal(origin, kind.ToInputOrigin());

    [Fact]
    public void ToString_LeavesTheSpokenWordsOut()
    {
        const string words = "my account number is 12345";

        Assert.DoesNotContain(words, new VoiceTranscript(words, InputOrigin.VoiceTranscript, 2, "local-speech", true).ToString());
        Assert.DoesNotContain(words, new TranscriptionUpdate(words, true).ToString());
        Assert.DoesNotContain(words, new VoiceReplyRequest("tenant", "user", words).ToString());
        Assert.DoesNotContain(words, new VoiceReplySegment(0, words, new byte[] { 1 }, "audio/wav", "local-speech", true).ToString());
    }

    [Fact]
    public void StreamingDefaults_AskForPartials_InSixteenKilohertzMono()
    {
        Assert.True(new StreamingTranscriptionRequest().PartialResults);
        Assert.Equal(16000, VoiceAudio.StreamingSampleRate);
        Assert.Equal(1, VoiceAudio.StreamingChannels);
        Assert.Equal(16, VoiceAudio.StreamingBitsPerSample);
    }
}

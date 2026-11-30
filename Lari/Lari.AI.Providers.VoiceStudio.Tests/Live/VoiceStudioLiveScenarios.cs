using Lari.AI.Core.Generation.Domain;
using Xunit;

namespace Lari.AI.Providers.VoiceStudio.Tests.Live;

/// <summary>
/// The scenarios of the VoiceStudio live suite. Each is independent and uses only the public factories, so the whole
/// public path (configuration, transport, client) is exercised. A failure message carries the adapter's message, which
/// includes the HTTP status and never the API key.
/// </summary>
internal static class VoiceStudioLiveScenarios
{
    public const string CloneNamePrefix = "l4ri-live-";

    /// <summary>The profile list answers a shape the adapter accepts; an empty list is a pass.</summary>
    public static async Task ListsProfiles(VoiceStudioLiveRun run, CancellationToken cancellationToken)
    {
        using var limit = Limit(run, cancellationToken);
        var profiles = await run.CreateCloningClient().ListProfilesAsync(limit.Token);

        Assert.NotNull(profiles);
        Assert.All(profiles, profile => Assert.False(string.IsNullOrWhiteSpace(profile.VoiceProfileId)));
    }

    /// <summary>Synthesizes "Test." as wav with an existing profile.</summary>
    public static async Task SynthesizesAShortPhraseWithAnExistingProfile(VoiceStudioLiveRun run, CancellationToken cancellationToken)
    {
        var profileId = run.ProfileId ?? throw new InvalidOperationException($"Set {VoiceStudioLiveVariables.ProfileId}.");
        using var limit = Limit(run, cancellationToken);

        var result = await run.CreateSpeechClient().SynthesizeAsync(
            new SpeechSynthesisRequest("Test.", profileId, OutputFormat: "wav"), limit.Token);

        AssertAudio(result.Content, result.ContentType);
    }

    /// <summary>Reads the stored reference recording of an existing profile.</summary>
    public static async Task ReadsReferenceAudio(VoiceStudioLiveRun run, CancellationToken cancellationToken)
    {
        var profileId = run.ProfileId ?? throw new InvalidOperationException($"Set {VoiceStudioLiveVariables.ProfileId}.");
        using var limit = Limit(run, cancellationToken);

        var audio = await run.CreateCloningClient().GetReferenceAudioAsync(profileId, limit.Token);

        AssertAudio(audio.Content, audio.ContentType);
    }

    /// <summary>
    /// Clones an operator-owned recording as <c>l4ri-live-&lt;guid&gt;</c> and checks that exactly one such profile
    /// exists afterwards. The adapter cannot delete a profile, so the operator removes it in VoiceStudio.
    /// </summary>
    public static async Task ClonesAndLeavesOneRecord(VoiceStudioLiveRun run, CancellationToken cancellationToken)
    {
        var file = run.ReferenceFile ?? throw new InvalidOperationException($"Set {VoiceStudioLiveVariables.ReferenceFile}.");
        var contentType = Path.GetExtension(file).ToLowerInvariant() switch
        {
            ".wav" => "audio/wav",
            ".mp3" => "audio/mpeg",
            ".flac" => "audio/flac",
            ".ogg" or ".opus" => "audio/ogg",
            _ => throw new ArgumentException("The live reference recording must be WAV, MP3, FLAC, OGG or Opus.", nameof(run))
        };
        var name = $"{CloneNamePrefix}{Guid.NewGuid():N}";
        var recording = await File.ReadAllBytesAsync(file, cancellationToken);
        using var limit = Limit(run, cancellationToken);
        var client = run.CreateCloningClient();

        var created = await client.CloneAsync(
            new VoiceCloningRequest(name, recording, contentType, Path.GetFileName(file), Language: "Auto"), limit.Token);

        Assert.False(string.IsNullOrWhiteSpace(created.VoiceProfileId));
        var profiles = await client.ListProfilesAsync(limit.Token);
        var matching = Assert.Single(profiles, profile => profile.Name == name);
        Assert.Equal(created.VoiceProfileId, matching.VoiceProfileId);
    }

    private static void AssertAudio(byte[]? content, string? contentType)
    {
        Assert.NotNull(content);
        Assert.NotEmpty(content);
        Assert.True(content.LongLength <= VoiceStudioLiveRun.MaxAudioBytes, "The audio is larger than the 5 MiB live cap.");
        Assert.StartsWith("audio/", contentType, StringComparison.OrdinalIgnoreCase);
    }

    private static CancellationTokenSource Limit(VoiceStudioLiveRun run, CancellationToken cancellationToken)
    {
        var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(run.Settings.MaxDuration);
        return limit;
    }
}

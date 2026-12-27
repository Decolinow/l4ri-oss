namespace Lari.AI.Core.Voice.Ports;

/// <summary>Keeps recorded audio for its owner until its retention ends.</summary>
public interface IVoiceAudioArchive
{
    /// <summary>Stores the audio as the user's media and returns its media id.</summary>
    Task<string> SaveAsync(
        string tenantId,
        string userId,
        byte[] audio,
        string contentType,
        string source,
        string? sessionId,
        int retentionDays,
        CancellationToken cancellationToken = default);
}

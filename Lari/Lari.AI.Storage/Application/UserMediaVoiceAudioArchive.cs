using Lari.AI.Core.Voice.Ports;
using Lari.AI.Storage.Ports;

namespace Lari.AI.Storage.Application;

/// <summary><see cref="IVoiceAudioArchive"/> over the user media store: the same quota, owner check and expiry sweep apply.</summary>
public sealed class UserMediaVoiceAudioArchive(IUserMediaStore media) : IVoiceAudioArchive
{
    /// <inheritdoc />
    public async Task<string> SaveAsync(
        string tenantId,
        string userId,
        byte[] audio,
        string contentType,
        string source,
        string? sessionId,
        int retentionDays,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(audio);
        using var content = new MemoryStream(audio, writable: false);
        var record = await media.PutAsync(
            tenantId,
            userId,
            new UserMediaPutRequest(contentType, audio.Length, source, SessionId: sessionId, Retention: TimeSpan.FromDays(retentionDays)),
            content,
            cancellationToken).ConfigureAwait(false);
        return record.MediaId;
    }
}

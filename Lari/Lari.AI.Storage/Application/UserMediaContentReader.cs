using Lari.AI.Core.UserMedia.Ports;
using Lari.AI.Storage.Ports;

namespace Lari.AI.Storage.Application;

/// <summary><see cref="IUserMediaContentReader"/> over the user media store, with the store's owner and expiry checks.</summary>
internal sealed class UserMediaContentReader(IUserMediaStore store) : IUserMediaContentReader
{
    public async Task<UserMediaContent> ReadAsync(
        string tenantId, string ownerUserId, string mediaId, long maxBytes, CancellationToken cancellationToken = default)
    {
        await using var read = await store.OpenReadAsync(tenantId, ownerUserId, mediaId, range: null, cancellationToken)
            .ConfigureAwait(false);
        if (read.Status != UserMediaReadStatus.Ok || read.Content is null || read.Record is null)
        {
            return new UserMediaContent(UserMediaContentStatus.Unavailable);
        }

        if (read.TotalLength > maxBytes)
        {
            return new UserMediaContent(UserMediaContentStatus.TooLarge);
        }

        var data = new byte[read.TotalLength];
        await read.Content.ReadExactlyAsync(data, cancellationToken).ConfigureAwait(false);
        return new UserMediaContent(UserMediaContentStatus.Ok, data, read.Record.ContentType);
    }
}

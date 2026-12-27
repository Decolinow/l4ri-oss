using Lari.AI.Core.Privacy;
using Lari.AI.Core.UserMedia.Ports;
using Lari.AI.Storage.Ports;

namespace Lari.AI.Storage.Application;

// Erasure leaves no tombstone behind: the record names the conversation and the file of a person who asked to be forgotten.
internal sealed class UserMediaDataSubjectStore(IUserMediaStore store, IUserMediaRecordStore records) : IDataSubjectMediaStore
{
    public async Task<int> DeleteAllForUserAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
    {
        var deleted = await store.DeleteAllForUserAsync(tenantId, userId, cancellationToken).ConfigureAwait(false);
        foreach (var record in await records.ListByOwnerAsync(tenantId, userId, cancellationToken).ConfigureAwait(false))
        {
            await records.RemoveAsync(tenantId, userId, record.MediaId, cancellationToken).ConfigureAwait(false);
        }

        return deleted;
    }
}

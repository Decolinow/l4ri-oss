using Lari.AI.Channels.Domain;
using Lari.AI.Channels.WhatsApp.Contracts;
using Lari.AI.Channels.WhatsApp.Domain;
using Xunit;
using Lari.AI.Channels.WhatsApp.Infrastructure.Blob;
using Lari.AI.Channels.WhatsApp.Tests.Infrastructure.ContractTests;

namespace Lari.AI.Channels.WhatsApp.Tests.Infrastructure.Blob;

/// <summary>Runs the shared <see cref="ChannelOutboxStoreContractTests"/> suite against <see cref="BlobChannelOutboxStore"/>.</summary>
public sealed class BlobChannelOutboxStoreTests : ChannelOutboxStoreContractTests, IDisposable
{
    private readonly List<string> _rootPaths = [];

    protected override IChannelOutboxStore CreateStore()
    {
        var accessor = BlobStoreTestSupport.CreateAccessor(out var rootPath);
        _rootPaths.Add(rootPath);
        return new BlobChannelOutboxStore(accessor);
    }

    [Fact]
    public async Task PurgeReadEntries_RemovesOnlyReadEntriesCreatedBeforeTheCutoff()
    {
        // Read entries are retained for a period and then removed. Entries that still drive delivery stay.
        var ct = TestContext.Current.CancellationToken;
        var store = new BlobChannelOutboxStore(BlobStoreTestSupport.CreateAccessor(out var rootPath));
        _rootPaths.Add(rootPath);
        var now = TestFixtures.Now;

        var readId = await store.EnqueueAsync(TestFixtures.Envelope(), now, ct);
        await store.MarkSendingAsync(readId, ct);
        await store.MarkAcceptedAsync(readId, "wamid.read", now, ct);
        await store.ApplyStatusUpdateAsync(new ChannelStatusUpdate("wamid.read", ChannelMessageStatus.Sent, now), ct);
        await store.ApplyStatusUpdateAsync(new ChannelStatusUpdate("wamid.read", ChannelMessageStatus.Delivered, now), ct);
        await store.ApplyStatusUpdateAsync(new ChannelStatusUpdate("wamid.read", ChannelMessageStatus.Read, now), ct);
        var pendingId = await store.EnqueueAsync(TestFixtures.Envelope(), now, ct);

        Assert.Equal(0, await store.PurgeReadEntriesAsync(now.AddDays(-1), ct));
        Assert.NotNull(await store.GetByIdAsync(readId, ct));

        Assert.Equal(1, await store.PurgeReadEntriesAsync(now.AddDays(1), ct));
        Assert.Null(await store.GetByIdAsync(readId, ct));
        Assert.NotNull(await store.GetByIdAsync(pendingId, ct));
    }

    public void Dispose() => BlobStoreTestSupport.DeleteAll(_rootPaths);
}

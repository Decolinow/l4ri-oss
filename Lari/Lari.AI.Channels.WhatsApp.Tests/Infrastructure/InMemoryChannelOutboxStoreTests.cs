using Lari.AI.Channels.Domain;
using Lari.AI.Channels.WhatsApp.Contracts;
using Lari.AI.Channels.WhatsApp.Domain;
using Lari.AI.Channels.WhatsApp.Infrastructure;
using Lari.AI.Channels.WhatsApp.Tests.Infrastructure.ContractTests;
using Xunit;

namespace Lari.AI.Channels.WhatsApp.Tests.Infrastructure;

public sealed class InMemoryChannelOutboxStoreTests : ChannelOutboxStoreContractTests
{
    protected override IChannelOutboxStore CreateStore() => new InMemoryChannelOutboxStore();

    [Fact]
    public async Task ConcurrentClaimsAndStatusUpdates_DoNotLoseAnAttemptCount()
    {
        var store = new InMemoryChannelOutboxStore();
        var id = await store.EnqueueAsync(TestFixtures.Envelope(), TestFixtures.Now, CancellationToken.None);
        await store.MarkSendingAsync(id, CancellationToken.None);
        await store.MarkAcceptedAsync(id, "wamid.out", TestFixtures.Now, CancellationToken.None);

        // 200 claims race with 200 status reports; every claim must be counted.
        var claims = Enumerable.Range(0, 200).Select(_ => Task.Run(() => store.MarkSendingAsync(id, CancellationToken.None), CancellationToken.None));
        var reports = Enumerable.Range(0, 200).Select(_ => Task.Run(() => store.ApplyStatusUpdateAsync(
            new ChannelStatusUpdate("wamid.out", ChannelMessageStatus.Sent, TestFixtures.Now), CancellationToken.None), CancellationToken.None));
        await Task.WhenAll(claims.Concat(reports));

        var entry = await store.GetByIdAsync(id, CancellationToken.None);
        Assert.Equal(201, entry!.Attempts);
    }
}

using System.Text;
using Lari.AI.Channels.WhatsApp.Contracts;
using Xunit;

namespace Lari.AI.Channels.WhatsApp.Tests.Infrastructure.ContractTests;

/// <summary>
/// Behavioral contract every combined <see cref="IWhatsAppWebhookInbox"/>/<see cref="IWhatsAppInboxStore"/>
/// implementation must satisfy: both the in-memory and blob-backed
/// adapters run this same suite so parity is enforced without duplicating
/// assertions.
/// </summary>
public abstract class WhatsAppInboxStoreContractTests
{
    protected abstract (IWhatsAppWebhookInbox Inbox, IWhatsAppInboxStore Store) CreateStore();

    [Fact]
    public async Task StoreAsync_StoresRawPayloadAndSignature()
    {
        var (inbox, store) = CreateStore();
        var body = Encoding.UTF8.GetBytes("""{"object":"whatsapp_business_account"}""");
        const string signature = "sha256=abc";

        await inbox.StoreAsync(body, signature, DateTimeOffset.UtcNow, CancellationToken.None);

        var batch = await store.GetUnprocessedAsync(10, 3, CancellationToken.None);
        var stored = Assert.Single(batch);
        Assert.Equal(signature, stored.Signature);
        Assert.Equal(body, stored.Payload);
    }

    [Fact]
    public async Task StoreAsync_DeduplicatesByteIdenticalPayloads()
    {
        var (inbox, store) = CreateStore();
        var body = Encoding.UTF8.GetBytes("""{"object":"whatsapp_business_account"}""");

        await inbox.StoreAsync(body, "sig-1", DateTimeOffset.UtcNow, CancellationToken.None);
        await inbox.StoreAsync(body, "sig-2", DateTimeOffset.UtcNow, CancellationToken.None);

        Assert.Single(await store.GetUnprocessedAsync(10, 3, CancellationToken.None));
    }

    [Fact]
    public async Task StoreAsync_KeepsBothDistinctPayloads()
    {
        var (inbox, store) = CreateStore();
        var first = Encoding.UTF8.GetBytes("""{"id":1}""");
        var second = Encoding.UTF8.GetBytes("""{"id":2}""");

        await inbox.StoreAsync(first, "sig-1", DateTimeOffset.UtcNow, CancellationToken.None);
        await inbox.StoreAsync(second, "sig-2", DateTimeOffset.UtcNow, CancellationToken.None);

        Assert.Equal(2, (await store.GetUnprocessedAsync(10, 3, CancellationToken.None)).Count);
    }

    [Fact]
    public async Task GetUnprocessedAsync_ExcludesClaimedEntriesUntilReleased()
    {
        var (inbox, store) = CreateStore();
        var body = Encoding.UTF8.GetBytes("""{"id":1}""");
        await inbox.StoreAsync(body, "sig-1", DateTimeOffset.UtcNow, CancellationToken.None);

        var firstClaim = await store.GetUnprocessedAsync(10, 3, CancellationToken.None);
        Assert.Single(firstClaim);

        Assert.Empty(await store.GetUnprocessedAsync(10, 3, CancellationToken.None));

        await store.ReleaseAsync(firstClaim[0].PayloadHash, CancellationToken.None);

        Assert.Single(await store.GetUnprocessedAsync(10, 3, CancellationToken.None));
    }

    [Fact]
    public async Task MarkProcessedAsync_ExcludesFromFutureBatches()
    {
        var (inbox, store) = CreateStore();
        var body = Encoding.UTF8.GetBytes("""{"id":1}""");
        await inbox.StoreAsync(body, "sig-1", DateTimeOffset.UtcNow, CancellationToken.None);

        var claim = await store.GetUnprocessedAsync(10, 3, CancellationToken.None);
        await store.MarkProcessedAsync(claim[0].PayloadHash, CancellationToken.None);

        Assert.Empty(await store.GetUnprocessedAsync(10, 3, CancellationToken.None));
    }

    [Fact]
    public async Task MarkFailedAsync_StopsRetryingAtMaxAttempts()
    {
        var (inbox, store) = CreateStore();
        var body = Encoding.UTF8.GetBytes("""{"id":1}""");
        await inbox.StoreAsync(body, "sig-1", DateTimeOffset.UtcNow, CancellationToken.None);

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var claim = await store.GetUnprocessedAsync(10, 3, CancellationToken.None);
            Assert.Single(claim);
            await store.MarkFailedAsync(claim[0].PayloadHash, "boom", CancellationToken.None);
        }

        Assert.Empty(await store.GetUnprocessedAsync(10, 3, CancellationToken.None));
    }
}

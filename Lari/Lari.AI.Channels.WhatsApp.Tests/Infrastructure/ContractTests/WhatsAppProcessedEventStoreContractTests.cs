using Lari.AI.Channels.WhatsApp.Contracts;
using Xunit;

namespace Lari.AI.Channels.WhatsApp.Tests.Infrastructure.ContractTests;

/// <summary>
/// Behavioral contract every <see cref="IWhatsAppProcessedEventStore"/>
/// implementation must satisfy: both the in-memory and blob-backed
/// adapters run this same suite so parity is enforced without duplicating
/// assertions.
/// </summary>
public abstract class WhatsAppProcessedEventStoreContractTests
{
    protected abstract IWhatsAppProcessedEventStore CreateStore();

    [Fact]
    public async Task TryMarkAsync_FirstCall_ReturnsTrue()
    {
        var store = CreateStore();

        var marked = await store.TryMarkAsync("whatsapp:inbound:123:wamid.1", CancellationToken.None);

        Assert.True(marked);
    }

    [Fact]
    public async Task TryMarkAsync_DuplicateCall_ReturnsFalse()
    {
        var store = CreateStore();
        const string eventKey = "whatsapp:inbound:123:wamid.1";

        await store.TryMarkAsync(eventKey, CancellationToken.None);
        var duplicate = await store.TryMarkAsync(eventKey, CancellationToken.None);

        Assert.False(duplicate);
    }

    [Fact]
    public async Task IsMarkedAsync_BeforeMark_ReturnsFalse()
    {
        var store = CreateStore();

        Assert.False(await store.IsMarkedAsync("whatsapp:status:wamid.1:sent:1700000000", CancellationToken.None));
    }

    [Fact]
    public async Task IsMarkedAsync_AfterMark_ReturnsTrue()
    {
        var store = CreateStore();
        const string eventKey = "whatsapp:status:wamid.1:sent:1700000000";

        await store.TryMarkAsync(eventKey, CancellationToken.None);

        Assert.True(await store.IsMarkedAsync(eventKey, CancellationToken.None));
    }

    [Fact]
    public async Task IsMarkedAsync_DoesNotMark()
    {
        var store = CreateStore();
        const string eventKey = "whatsapp:status:wamid.1:sent:1700000000";

        await store.IsMarkedAsync(eventKey, CancellationToken.None);

        Assert.True(await store.TryMarkAsync(eventKey, CancellationToken.None));
    }
}

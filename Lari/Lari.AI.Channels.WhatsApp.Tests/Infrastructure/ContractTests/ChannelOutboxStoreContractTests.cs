using Lari.AI.Channels.Domain;
using Lari.AI.Channels.WhatsApp.Contracts;
using Lari.AI.Channels.WhatsApp.Domain;
using Lari.AI.Channels.WhatsApp.Tests;
using Xunit;

namespace Lari.AI.Channels.WhatsApp.Tests.Infrastructure.ContractTests;

/// <summary>
/// Behavioral contract every <see cref="IChannelOutboxStore"/> implementation
/// must satisfy: both the in-memory and blob-backed adapters run
/// this same suite so parity is enforced without duplicating assertions.
/// </summary>
public abstract class ChannelOutboxStoreContractTests
{
    private static readonly DateTimeOffset Now = TestFixtures.Now;

    protected abstract IChannelOutboxStore CreateStore();

    [Fact]
    public async Task EnqueueAsync_CreatesPendingEntry()
    {
        var store = CreateStore();
        var id = await store.EnqueueAsync(TestFixtures.Envelope(), Now, CancellationToken.None);

        var entry = await store.GetByIdAsync(id, CancellationToken.None);

        Assert.NotNull(entry);
        Assert.Equal(OutboxEntryStatus.Pending, entry!.Status);
        Assert.Equal(0, entry.Attempts);
        Assert.Equal(Now, entry.CreatedAt);
        Assert.Equal(Now.AddDays(1), entry.WindowExpiresAt);
        Assert.Null(entry.ProviderMessageId);
    }

    [Fact]
    public async Task GetPendingAsync_OrdersByCreatedAtAndLimitsBatch()
    {
        var store = CreateStore();
        await store.EnqueueAsync(TestFixtures.Envelope(), Now.AddHours(-2), CancellationToken.None);
        await store.EnqueueAsync(TestFixtures.Envelope(), Now.AddHours(-1), CancellationToken.None);
        await store.EnqueueAsync(TestFixtures.Envelope(), Now, CancellationToken.None);

        var batch = await store.GetPendingAsync(2, Now, CancellationToken.None);

        Assert.Equal(2, batch.Count);
        Assert.Equal(Now.AddHours(-2), batch[0].CreatedAt);
        Assert.Equal(Now.AddHours(-1), batch[1].CreatedAt);
    }

    [Fact]
    public async Task GetPendingAsync_ExcludesAcceptedAndFutureRetries()
    {
        var store = CreateStore();
        var acceptedId = await store.EnqueueAsync(TestFixtures.Envelope(), Now, CancellationToken.None);
        await store.MarkSendingAsync(acceptedId, CancellationToken.None);
        await store.MarkAcceptedAsync(acceptedId, "wamid.out", Now, CancellationToken.None);

        var failedId = await store.EnqueueAsync(TestFixtures.Envelope(), Now, CancellationToken.None);
        await store.MarkSendingAsync(failedId, CancellationToken.None);
        await store.MarkSendFailedAsync(failedId, "131000", "boom", Now, 5, CancellationToken.None);

        Assert.Empty(await store.GetPendingAsync(10, Now, CancellationToken.None));
        Assert.Single(await store.GetPendingAsync(10, Now.AddSeconds(3), CancellationToken.None));
    }

    [Fact]
    public async Task MarkSendFailedAsync_SchedulesExponentialBackoff()
    {
        var store = CreateStore();
        var id = await store.EnqueueAsync(TestFixtures.Envelope(), Now, CancellationToken.None);
        await store.MarkSendingAsync(id, CancellationToken.None);
        await store.MarkSendFailedAsync(id, "131000", "boom", Now, 5, CancellationToken.None);

        var entry = await store.GetByIdAsync(id, CancellationToken.None);

        Assert.Equal(OutboxEntryStatus.Failed, entry!.Status);
        Assert.Equal(Now.AddSeconds(2), entry.NextAttemptAt);
        Assert.Equal("131000: boom", entry.LastError);
    }

    [Fact]
    public async Task MarkSendFailedAsync_DeadLettersAtMaxAttempts()
    {
        var store = CreateStore();
        var id = await store.EnqueueAsync(TestFixtures.Envelope(), Now, CancellationToken.None);

        for (var attempt = 0; attempt < 5; attempt++)
        {
            await store.MarkSendingAsync(id, CancellationToken.None);
            await store.MarkSendFailedAsync(
                id,
                "131000",
                "boom",
                Now.AddSeconds(attempt),
                5,
                CancellationToken.None);
        }

        var entry = await store.GetByIdAsync(id, CancellationToken.None);

        Assert.Equal(OutboxEntryStatus.DeadLetter, entry!.Status);
        Assert.Equal(5, entry.Attempts);
    }

    [Fact]
    public async Task MarkAcceptedAsync_RecordsProviderIdAndClearsError()
    {
        var store = CreateStore();
        var id = await store.EnqueueAsync(TestFixtures.Envelope(), Now, CancellationToken.None);
        await store.MarkSendingAsync(id, CancellationToken.None);
        await store.MarkSendFailedAsync(id, "131000", "boom", Now, 5, CancellationToken.None);
        await store.MarkSendingAsync(id, CancellationToken.None);
        await store.MarkAcceptedAsync(id, "wamid.out", Now, CancellationToken.None);

        var entry = await store.GetByIdAsync(id, CancellationToken.None);

        Assert.Equal(OutboxEntryStatus.Accepted, entry!.Status);
        Assert.Equal("wamid.out", entry.ProviderMessageId);
        Assert.Equal(2, entry.Attempts);
        Assert.Null(entry.LastError);
    }

    [Fact]
    public async Task HoldAsync_ReschedulesAsPending()
    {
        var store = CreateStore();
        var id = await store.EnqueueAsync(TestFixtures.Envelope(), Now, CancellationToken.None);
        var nextAttemptAt = Now.AddMinutes(15);

        await store.HoldAsync(id, nextAttemptAt, CancellationToken.None);

        var entry = await store.GetByIdAsync(id, CancellationToken.None);

        Assert.Equal(OutboxEntryStatus.Pending, entry!.Status);
        Assert.Equal(nextAttemptAt, entry.NextAttemptAt);
    }

    [Fact]
    public async Task HoldAsync_RecordsTheReason_UntilTheNextAttempt()
    {
        var store = CreateStore();
        var id = await store.EnqueueAsync(TestFixtures.Envelope(), Now, CancellationToken.None);

        await store.HoldAsync(id, Now.AddMinutes(15), "motivo", CancellationToken.None);
        Assert.Equal("motivo", (await store.GetByIdAsync(id, CancellationToken.None))!.HoldReason);

        await store.MarkSendingAsync(id, CancellationToken.None);
        Assert.Null((await store.GetByIdAsync(id, CancellationToken.None))!.HoldReason);
    }

    [Fact]
    public async Task RefreshServiceWindowAsync_MakesHeldEntryDueAgain()
    {
        var store = CreateStore();
        var envelope = TestFixtures.Envelope(windowExpiresAt: Now.AddMinutes(-1));
        var id = await store.EnqueueAsync(envelope, Now, CancellationToken.None);
        await store.HoldAsync(id, Now.AddMinutes(15), CancellationToken.None);

        var refreshed = Now.AddHours(24);
        await store.RefreshServiceWindowAsync(envelope.ConversationId, refreshed, CancellationToken.None);

        var entry = await store.GetByIdAsync(id, CancellationToken.None);

        Assert.Equal(refreshed, entry!.WindowExpiresAt);
        Assert.Null(entry.NextAttemptAt);
        Assert.Single(await store.GetPendingAsync(10, Now, CancellationToken.None));
    }

    [Fact]
    public async Task RefreshServiceWindowAsync_PreservesTransportBackoffOnFailedEntries()
    {
        var store = CreateStore();
        var envelope = TestFixtures.Envelope();
        var id = await store.EnqueueAsync(envelope, Now, CancellationToken.None);
        await store.MarkSendingAsync(id, CancellationToken.None);
        await store.MarkSendFailedAsync(id, "131000", "boom", Now, 5, CancellationToken.None);

        await store.RefreshServiceWindowAsync(envelope.ConversationId, Now.AddHours(24), CancellationToken.None);

        var entry = await store.GetByIdAsync(id, CancellationToken.None);

        Assert.Equal(Now.AddHours(24), entry!.WindowExpiresAt);
        Assert.Equal(Now.AddSeconds(2), entry.NextAttemptAt);
        Assert.Equal(OutboxEntryStatus.Failed, entry.Status);
    }

    [Fact]
    public async Task RefreshServiceWindowAsync_DoesNotTouchAcceptedEntries()
    {
        var store = CreateStore();
        var envelope = TestFixtures.Envelope();
        var id = await store.EnqueueAsync(envelope, Now, CancellationToken.None);
        await store.MarkSendingAsync(id, CancellationToken.None);
        await store.MarkAcceptedAsync(id, "wamid.out", Now, CancellationToken.None);

        await store.RefreshServiceWindowAsync(envelope.ConversationId, Now.AddHours(48), CancellationToken.None);

        var entry = await store.GetByIdAsync(id, CancellationToken.None);

        Assert.Equal(Now.AddDays(1), entry!.WindowExpiresAt);
        Assert.Equal(OutboxEntryStatus.Accepted, entry.Status);
    }

    [Fact]
    public async Task GetPendingAsync_NeverReturnsAnAcceptedMessageThatAWebhookReportedAsFailed()
    {
        // The first copy may still reach the recipient: resending it would publish the message twice.
        var store = CreateStore();
        var id = await store.EnqueueAsync(TestFixtures.Envelope(), Now, CancellationToken.None);
        await store.MarkSendingAsync(id, CancellationToken.None);
        await store.MarkAcceptedAsync(id, "wamid.out", Now, CancellationToken.None);

        await store.ApplyStatusUpdateAsync(
            new ChannelStatusUpdate("wamid.out", ChannelMessageStatus.Failed, Now, "undeliverable"),
            CancellationToken.None);

        var entry = await store.GetByIdAsync(id, CancellationToken.None);
        Assert.Equal(OutboxEntryStatus.Failed, entry!.Status);
        Assert.Empty(await store.GetPendingAsync(10, Now.AddDays(30), CancellationToken.None));
    }

    [Fact]
    public async Task ApplyStatusUpdateAsync_UpgradesMonotonically()
    {
        var store = CreateStore();
        var id = await store.EnqueueAsync(TestFixtures.Envelope(), Now, CancellationToken.None);
        await store.MarkSendingAsync(id, CancellationToken.None);
        await store.MarkAcceptedAsync(id, "wamid.out", Now, CancellationToken.None);

        await store.ApplyStatusUpdateAsync(
            new ChannelStatusUpdate("wamid.out", ChannelMessageStatus.Sent, Now),
            CancellationToken.None);
        await store.ApplyStatusUpdateAsync(
            new ChannelStatusUpdate("wamid.out", ChannelMessageStatus.Delivered, Now),
            CancellationToken.None);
        await store.ApplyStatusUpdateAsync(
            new ChannelStatusUpdate("wamid.out", ChannelMessageStatus.Read, Now),
            CancellationToken.None);

        var entry = await store.GetByIdAsync(id, CancellationToken.None);

        Assert.Equal(OutboxEntryStatus.Read, entry!.Status);
    }

    [Fact]
    public async Task ApplyStatusUpdateAsync_IgnoresDowngrade()
    {
        var store = CreateStore();
        var id = await store.EnqueueAsync(TestFixtures.Envelope(), Now, CancellationToken.None);
        await store.MarkSendingAsync(id, CancellationToken.None);
        await store.MarkAcceptedAsync(id, "wamid.out", Now, CancellationToken.None);
        await store.ApplyStatusUpdateAsync(
            new ChannelStatusUpdate("wamid.out", ChannelMessageStatus.Read, Now),
            CancellationToken.None);

        await store.ApplyStatusUpdateAsync(
            new ChannelStatusUpdate("wamid.out", ChannelMessageStatus.Delivered, Now),
            CancellationToken.None);

        var entry = await store.GetByIdAsync(id, CancellationToken.None);

        Assert.Equal(OutboxEntryStatus.Read, entry!.Status);
    }

    [Fact]
    public async Task ApplyStatusUpdateAsync_UnknownProviderId_IsIgnored()
    {
        var store = CreateStore();
        var id = await store.EnqueueAsync(TestFixtures.Envelope(), Now, CancellationToken.None);

        await store.ApplyStatusUpdateAsync(
            new ChannelStatusUpdate("wamid.other", ChannelMessageStatus.Sent, Now),
            CancellationToken.None);

        var entry = await store.GetByIdAsync(id, CancellationToken.None);
        Assert.Equal(OutboxEntryStatus.Pending, entry!.Status);
    }

    [Fact]
    public async Task ApplyStatusUpdateAsync_NotYetAccepted_IsIgnored()
    {
        var store = CreateStore();
        var id = await store.EnqueueAsync(TestFixtures.Envelope(), Now, CancellationToken.None);

        await store.ApplyStatusUpdateAsync(
            new ChannelStatusUpdate("wamid.out", ChannelMessageStatus.Sent, Now),
            CancellationToken.None);

        var entry = await store.GetByIdAsync(id, CancellationToken.None);

        Assert.Equal(OutboxEntryStatus.Pending, entry!.Status);
    }
}

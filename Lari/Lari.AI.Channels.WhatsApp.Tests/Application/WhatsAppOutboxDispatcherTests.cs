using System.Net.Http;
using Lari.AI.Channels.Domain;
using Lari.AI.Channels.Ports;
using Lari.AI.Channels.WhatsApp.Application;
using Lari.AI.Channels.WhatsApp.Configuration;
using Lari.AI.Channels.WhatsApp.Contracts;
using Lari.AI.Channels.WhatsApp.Domain;
using Lari.AI.Channels.WhatsApp.Infrastructure;
using Lari.AI.Channels.WhatsApp.Tests.Application.Fakes;
using Lari.AI.Channels.WhatsApp.Tests.Infrastructure;
using Lari.AI.Core.Identity.Domain;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Channels.WhatsApp.Tests.Application;

public sealed class WhatsAppOutboxDispatcherTests
{
    private static readonly DateTimeOffset Now = TestFixtures.Now;

    private static WhatsAppOptions Options(int maxOutboxAttempts = 5)
        => new()
        {
            TenantId = "tenant-1",
            MaxOutboxAttempts = maxOutboxAttempts,
            HoldRetryDelay = TimeSpan.FromMinutes(15),
        };

    [Fact]
    public async Task DispatchDueAsync_Success_RecordsAcceptedWithProviderId()
    {
        var store = new InMemoryChannelOutboxStore();
        var sender = new FakeSender(_ => Task.FromResult(OutboundSendResult.Success("wamid.out")));
        var dispatcher = CreateDispatcher(store, sender);

        var id = await store.EnqueueAsync(TestFixtures.Envelope(), Now, CancellationToken.None);
        var dispatched = await dispatcher.DispatchDueAsync(10, CancellationToken.None);

        Assert.Equal(1, dispatched);
        Assert.Single(sender.Sent);

        var entry = await store.GetByIdAsync(id, CancellationToken.None);
        Assert.Equal(OutboxEntryStatus.Accepted, entry!.Status);
        Assert.Equal("wamid.out", entry.ProviderMessageId);
        Assert.Equal(1, entry.Attempts);
        Assert.Equal(Now, entry.SentAt);
    }

    [Fact]
    public async Task DispatchDueAsync_Failure_ReschedulesWithBackoff()
    {
        var store = new InMemoryChannelOutboxStore();
        var sender = new FakeSender(_ => Task.FromResult(OutboundSendResult.Failure("131000", "network error", retryable: true)));
        var clock = new MutableTimeProvider(Now);
        var dispatcher = CreateDispatcher(store, sender, clock);

        var id = await store.EnqueueAsync(TestFixtures.Envelope(), Now, CancellationToken.None);
        await dispatcher.DispatchDueAsync(10, CancellationToken.None);

        var entry = await store.GetByIdAsync(id, CancellationToken.None);
        Assert.Equal(OutboxEntryStatus.Failed, entry!.Status);
        Assert.Equal(Now.AddSeconds(2), entry.NextAttemptAt);
        Assert.Equal("131000: network error", entry.LastError);

        clock.Advance(TimeSpan.FromSeconds(3));
        await dispatcher.DispatchDueAsync(10, CancellationToken.None);

        entry = await store.GetByIdAsync(id, CancellationToken.None);
        Assert.Equal(OutboxEntryStatus.Failed, entry!.Status);
        Assert.Equal(2, entry.Attempts);
        Assert.Equal(Now.AddSeconds(3).AddSeconds(4), entry.NextAttemptAt);
    }

    [Fact]
    public async Task DispatchDueAsync_DeadLettersAfterMaxAttempts()
    {
        var store = new InMemoryChannelOutboxStore();
        var sender = new FakeSender(_ => Task.FromResult(OutboundSendResult.Failure("131000", "boom", retryable: true)));
        var dispatcher = CreateDispatcher(store, sender, maxOutboxAttempts: 1);

        var id = await store.EnqueueAsync(TestFixtures.Envelope(), Now, CancellationToken.None);
        await dispatcher.DispatchDueAsync(10, CancellationToken.None);

        var entry = await store.GetByIdAsync(id, CancellationToken.None);

        Assert.Equal(OutboxEntryStatus.DeadLetter, entry!.Status);
        Assert.Equal(1, entry.Attempts);
    }

    [Fact]
    public async Task DispatchDueAsync_AmbiguousTransportException_IsNotRepublished()
    {
        // A transport exception can fire after the Graph API already accepted the
        // message, so the dispatcher must not re-send it. The entry is dead-lettered
        // and a later dispatch leaves it alone.
        var store = new InMemoryChannelOutboxStore();
        var sender = new FakeSender(_ => throw new HttpRequestException("Connection reset by peer."));
        var clock = new MutableTimeProvider(Now);
        var dispatcher = CreateDispatcher(store, sender, clock);

        var id = await store.EnqueueAsync(TestFixtures.Envelope(), Now, CancellationToken.None);
        await dispatcher.DispatchDueAsync(10, CancellationToken.None);

        var entry = await store.GetByIdAsync(id, CancellationToken.None);
        Assert.Equal(OutboxEntryStatus.DeadLetter, entry!.Status);
        Assert.Contains("Connection reset", entry.LastError);

        clock.Advance(TimeSpan.FromHours(1));
        await dispatcher.DispatchDueAsync(10, CancellationToken.None);

        Assert.Single(sender.Sent);
        entry = await store.GetByIdAsync(id, CancellationToken.None);
        Assert.Equal(OutboxEntryStatus.DeadLetter, entry!.Status);
        Assert.Equal(1, entry.Attempts);
    }

    [Fact]
    public async Task DispatchDueAsync_NonRetryableFailureResult_IsDeadLetteredWithoutRepublishing()
    {
        var store = new InMemoryChannelOutboxStore();
        var sender = new FakeSender(_ => Task.FromResult(OutboundSendResult.Failure("400", "Invalid recipient.")));
        var clock = new MutableTimeProvider(Now);
        var dispatcher = CreateDispatcher(store, sender, clock);

        var id = await store.EnqueueAsync(TestFixtures.Envelope(), Now, CancellationToken.None);
        await dispatcher.DispatchDueAsync(10, CancellationToken.None);

        var entry = await store.GetByIdAsync(id, CancellationToken.None);
        Assert.Equal(OutboxEntryStatus.DeadLetter, entry!.Status);
        Assert.Equal("400: Invalid recipient.", entry.LastError);

        clock.Advance(TimeSpan.FromHours(1));
        await dispatcher.DispatchDueAsync(10, CancellationToken.None);

        Assert.Single(sender.Sent);
    }

    [Fact]
    public async Task DispatchDueAsync_RateLimitedResult_IsRetriedAfterBackoff()
    {
        // HTTP 429 is classified as transient by the sender: the provider did not
        // accept the message, so it is rescheduled and re-sent.
        var store = new InMemoryChannelOutboxStore();
        var sender = new FakeSender(_ => Task.FromResult(OutboundSendResult.Failure("429", "Rate limit hit.", retryable: true)));
        var clock = new MutableTimeProvider(Now);
        var dispatcher = CreateDispatcher(store, sender, clock);

        var id = await store.EnqueueAsync(TestFixtures.Envelope(), Now, CancellationToken.None);
        await dispatcher.DispatchDueAsync(10, CancellationToken.None);

        var entry = await store.GetByIdAsync(id, CancellationToken.None);
        Assert.Equal(OutboxEntryStatus.Failed, entry!.Status);

        clock.Advance(TimeSpan.FromSeconds(3));
        await dispatcher.DispatchDueAsync(10, CancellationToken.None);

        Assert.Equal(2, sender.Sent.Count);
        entry = await store.GetByIdAsync(id, CancellationToken.None);
        Assert.Equal(2, entry!.Attempts);
    }

    [Fact]
    public async Task DispatchDueAsync_RefreshedServiceWindow_DeliversPreviouslyHeldEntry()
    {
        var store = new InMemoryChannelOutboxStore();
        var sender = new FakeSender(_ => Task.FromResult(OutboundSendResult.Success("wamid.out")));
        var dispatcher = CreateDispatcher(store, sender);

        var envelope = TestFixtures.Envelope(windowExpiresAt: Now.AddMinutes(-1));
        var id = await store.EnqueueAsync(envelope, Now, CancellationToken.None);

        await dispatcher.DispatchDueAsync(10, CancellationToken.None);
        Assert.Empty(sender.Sent);
        Assert.Equal(
            OutboxEntryStatus.Pending,
            (await store.GetByIdAsync(id, CancellationToken.None))!.Status);

        // A new customer message reopens the window; the worker refreshes the
        // snapshot on the held reply so it becomes deliverable.
        await store.RefreshServiceWindowAsync(envelope.ConversationId, Now.AddHours(24), CancellationToken.None);
        await dispatcher.DispatchDueAsync(10, CancellationToken.None);

        Assert.Single(sender.Sent);
        Assert.Equal(
            OutboxEntryStatus.Accepted,
            (await store.GetByIdAsync(id, CancellationToken.None))!.Status);
    }

    [Fact]
    public async Task DispatchDueAsync_ExpiredWindow_HoldsWithoutSending()
    {
        var store = new InMemoryChannelOutboxStore();
        var sender = new FakeSender(_ => throw new InvalidOperationException("must not send"));
        var dispatcher = CreateDispatcher(store, sender);

        var id = await store.EnqueueAsync(
            TestFixtures.Envelope(windowExpiresAt: Now.AddMinutes(-1)),
            Now,
            CancellationToken.None);
        var dispatched = await dispatcher.DispatchDueAsync(10, CancellationToken.None);

        Assert.Equal(1, dispatched);
        Assert.Empty(sender.Sent);

        var entry = await store.GetByIdAsync(id, CancellationToken.None);
        Assert.Equal(OutboxEntryStatus.Pending, entry!.Status);
        Assert.Equal(Now.AddMinutes(15), entry.NextAttemptAt);
    }

    [Theory]
    [InlineData(TenantStatus.Suspended)]
    [InlineData(TenantStatus.Deleted)]
    public async Task DispatchDueAsync_InactiveTenant_HoldsWithoutSending(TenantStatus status)
    {
        var store = new InMemoryChannelOutboxStore();
        var sender = new FakeSender(_ => Task.FromResult(OutboundSendResult.Success("wamid.out")));
        var tenants = new StatusTenantStore(status);
        var clock = new MutableTimeProvider(Now);
        var options = Options();
        var dispatcher = new WhatsAppOutboxDispatcher(
            store, sender, new ServiceWindowOutboxDeliveryPolicy(), Microsoft.Extensions.Options.Options.Create(options), clock, tenants: tenants);
        var id = await store.EnqueueAsync(TestFixtures.Envelope(), Now, CancellationToken.None);

        await dispatcher.DispatchDueAsync(10, CancellationToken.None);

        Assert.Empty(sender.Sent);
        var entry = await store.GetByIdAsync(id, CancellationToken.None);
        Assert.Equal((OutboxEntryStatus.Pending, 0), (entry!.Status, entry.Attempts));
        Assert.Equal(Now.AddMinutes(15), entry.NextAttemptAt);

        tenants.Status = TenantStatus.Active;
        clock.Advance(TimeSpan.FromMinutes(15));
        await dispatcher.DispatchDueAsync(10, CancellationToken.None);

        Assert.Single(sender.Sent);
    }

    [Fact]
    public async Task DispatchDueAsync_RespectsBatchLimit()
    {
        var store = new InMemoryChannelOutboxStore();
        var sender = new FakeSender(_ => Task.FromResult(OutboundSendResult.Success("wamid.out")));
        var dispatcher = CreateDispatcher(store, sender);

        await store.EnqueueAsync(TestFixtures.Envelope(), Now, CancellationToken.None);
        await store.EnqueueAsync(TestFixtures.Envelope(), Now, CancellationToken.None);
        await store.EnqueueAsync(TestFixtures.Envelope(), Now, CancellationToken.None);

        var dispatched = await dispatcher.DispatchDueAsync(2, CancellationToken.None);

        Assert.Equal(2, dispatched);
        Assert.Equal(2, sender.Sent.Count);
    }

    private static WhatsAppOutboxDispatcher CreateDispatcher(
        IChannelOutboxStore store,
        IChannelOutboundSender sender,
        TimeProvider? clock = null,
        int maxOutboxAttempts = 5)
        => new(
            store,
            sender,
            new ServiceWindowOutboxDeliveryPolicy(),
            Microsoft.Extensions.Options.Options.Create(Options(maxOutboxAttempts)),
            clock ?? new MutableTimeProvider(Now));

    private sealed class FakeSender(
        Func<OutboundChannelMessage, Task<OutboundSendResult>> handler) : IChannelOutboundSender
    {
        private readonly List<OutboundChannelMessage> _sent = [];

        public IReadOnlyList<OutboundChannelMessage> Sent => _sent;

        public Task<OutboundSendResult> SendAsync(
            OutboundChannelMessage message,
            CancellationToken cancellationToken)
        {
            _sent.Add(message);
            return handler(message);
        }
    }
}

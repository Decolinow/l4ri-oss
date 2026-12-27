using System.Text;
using Lari.AI.Channels.WhatsApp.Infrastructure;
using Lari.AI.Core.ChannelApprovals;
using Lari.AI.Runtime.ChannelApprovals;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Lari.AI.Channels.WhatsApp.Tests.Infrastructure;

public sealed class WhatsAppPrivacyTests
{
    [Fact]
    public async Task Erasing_a_user_removes_links_and_text_and_leaves_others()
    {
        var ct = TestContext.Current.CancellationToken;
        var outbox = new InMemoryChannelOutboxStore();
        var inbox = new InMemoryWhatsAppWebhookInbox();
        var links = new InMemoryChannelSenderLinkStore();
        var prompts = new InMemoryChannelApprovalPromptStore();
        var envelope = TestFixtures.Envelope();
        var number = envelope.RecipientId.TrimStart('+');
        const string other = "5521999990000";

        await links.TryAddAsync(new ChannelSenderLink
        {
            Id = Guid.NewGuid(), TenantId = envelope.TenantId, Channel = "whatsapp", ChannelAccountId = envelope.ChannelAccountId,
            SenderId = number, UserId = "alice", CreatedBy = "admin", CreatedAt = TestFixtures.Now
        }, ct);
        await outbox.EnqueueAsync(envelope, TestFixtures.Now, ct);
        await outbox.EnqueueAsync(envelope with { RecipientId = other }, TestFixtures.Now, ct);
        await inbox.StoreAsync(Body(envelope.ChannelAccountId, number, other), "sig", TestFixtures.Now, ct);

        var participant = new WhatsAppPrivacyParticipant(outbox, inbox, links, prompts);
        var subject = new Lari.AI.Core.Privacy.DataSubjectErasureRequest(envelope.TenantId, "alice");
        Assert.Equal(3, (await participant.ExportAsync(subject, ct)).Count);

        await participant.EraseAsync(subject, ct);

        Assert.Empty(await participant.ExportAsync(subject, ct));
        Assert.Empty(await links.ListAsync(envelope.TenantId, ct));
        Assert.Equal(other, Assert.Single(outbox.All).RecipientId);
        var left = Encoding.UTF8.GetString(Assert.Single(inbox.All).Payload);
        Assert.DoesNotContain(number, left);
        Assert.Contains(other, left);
    }

    [Fact]
    public async Task The_sweep_removes_text_older_than_180_days()
    {
        var ct = TestContext.Current.CancellationToken;
        var outbox = new InMemoryChannelOutboxStore();
        var inbox = new InMemoryWhatsAppWebhookInbox();
        await outbox.EnqueueAsync(TestFixtures.Envelope(), TestFixtures.Now, ct);
        await inbox.StoreAsync(Body("1", "5511911112222", "5521999990000"), "sig", TestFixtures.Now, ct);

        WhatsAppOutboxRetentionService At(int days) => new(
            outbox, NullLogger<WhatsAppOutboxRetentionService>.Instance, new MutableTimeProvider(TestFixtures.Now.AddDays(days)), inbox);

        Assert.Equal(0, await At(179).SweepAsync(ct));
        Assert.Equal(2, await At(181).SweepAsync(ct));
        Assert.Empty(outbox.All);
        Assert.Empty(inbox.All);
    }

    private static byte[] Body(string account, string first, string second) => Encoding.UTF8.GetBytes(
        $$$"""
        {"entry":[{"changes":[{"value":{"metadata":{"phone_number_id":"{{{account}}}"},"messages":[
          {"from":"{{{first}}}","text":{"body":"a"}},{"from":"{{{second}}}","text":{"body":"b"}}]}}]}]}
        """);
}

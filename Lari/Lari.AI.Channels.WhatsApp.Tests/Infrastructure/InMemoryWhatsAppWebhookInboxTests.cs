using Lari.AI.Channels.WhatsApp.Contracts;
using Lari.AI.Channels.WhatsApp.Infrastructure;
using Lari.AI.Channels.WhatsApp.Tests.Infrastructure.ContractTests;

namespace Lari.AI.Channels.WhatsApp.Tests.Infrastructure;

public sealed class InMemoryWhatsAppWebhookInboxTests : WhatsAppInboxStoreContractTests
{
    protected override (IWhatsAppWebhookInbox Inbox, IWhatsAppInboxStore Store) CreateStore()
    {
        var inbox = new InMemoryWhatsAppWebhookInbox();
        return (inbox, inbox);
    }
}

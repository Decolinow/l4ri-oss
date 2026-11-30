using Lari.AI.Channels.WhatsApp.Contracts;
using Lari.AI.Channels.WhatsApp.Infrastructure;
using Lari.AI.Channels.WhatsApp.Tests.Infrastructure.ContractTests;

namespace Lari.AI.Channels.WhatsApp.Tests.Infrastructure;

public sealed class InMemoryWhatsAppProcessedEventStoreTests : WhatsAppProcessedEventStoreContractTests
{
    protected override IWhatsAppProcessedEventStore CreateStore() => new InMemoryWhatsAppProcessedEventStore();
}

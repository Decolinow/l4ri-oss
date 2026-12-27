using Lari.AI.Channels.WhatsApp.Infrastructure;
using Lari.AI.Core.ChannelSettings;

namespace Lari.AI.ContractTests;

public sealed class InMemoryWhatsAppSpendStoreContractTests : WhatsAppSpendStoreContractTests
{
    protected override Task<IWhatsAppSpendStore?> CreateStoreAsync()
        => Task.FromResult<IWhatsAppSpendStore?>(new InMemoryWhatsAppSpendStore());
}

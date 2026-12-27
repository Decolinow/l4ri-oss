using Lari.AI.Channels.WhatsApp.Configuration;
using Lari.AI.Core.ChannelSettings;

namespace Lari.AI.ContractTests;

public sealed class InMemoryWhatsAppSettingsStoreContractTests : WhatsAppSettingsStoreContractTests
{
    protected override Task<IWhatsAppSettingsStore?> CreateStoreAsync()
        => Task.FromResult<IWhatsAppSettingsStore?>(new InMemoryWhatsAppSettingsStore());
}

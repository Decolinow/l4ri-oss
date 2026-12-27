using Lari.AI.Core.Voice.Ports;
using Lari.AI.Runtime.Voice;

namespace Lari.AI.ContractTests;

public sealed class InMemoryVoiceSettingsStoreContractTests : VoiceSettingsStoreContractTests
{
    protected override Task<IVoiceSettingsStore?> CreateStoreAsync()
        => Task.FromResult<IVoiceSettingsStore?>(new InMemoryVoiceSettingsStore());
}

public sealed class InMemoryVoiceActivityStoreContractTests : VoiceActivityStoreContractTests
{
    protected override Task<IVoiceActivityStore?> CreateStoreAsync()
        => Task.FromResult<IVoiceActivityStore?>(new InMemoryVoiceActivityStore());
}

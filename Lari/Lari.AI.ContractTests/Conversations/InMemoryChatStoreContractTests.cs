using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;

namespace Lari.AI.ContractTests.Conversations;

public sealed class InMemoryChatStoreContractTests : ChatStoreContractTests
{
    protected override Task<(IChatSessionStore Sessions, IChatMessageStore Messages)?> CreateStoresAsync()
    {
        var store = new InMemoryChatStore();
        return Task.FromResult<(IChatSessionStore, IChatMessageStore)?>((store, store));
    }
}

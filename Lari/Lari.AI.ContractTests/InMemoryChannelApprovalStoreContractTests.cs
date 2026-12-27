using Lari.AI.Core.ChannelApprovals;
using Lari.AI.Runtime.ChannelApprovals;

namespace Lari.AI.ContractTests;

public sealed class InMemoryChannelApprovalStoreContractTests : ChannelApprovalStoreContractTests
{
    protected override Task<(IChannelApprovalPromptStore Prompts, IChannelSenderLinkStore Links)?> CreateStoresAsync()
        => Task.FromResult<(IChannelApprovalPromptStore, IChannelSenderLinkStore)?>(
            (new InMemoryChannelApprovalPromptStore(), new InMemoryChannelSenderLinkStore()));
}

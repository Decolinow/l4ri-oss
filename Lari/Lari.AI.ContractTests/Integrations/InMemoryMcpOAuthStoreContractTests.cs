using Lari.AI.Core.Integrations.OAuth;
using Lari.AI.Runtime.Integrations.Infrastructure.InMemory;

namespace Lari.AI.ContractTests.Integrations;

public sealed class InMemoryMcpOAuthStoreContractTests : McpOAuthStoreContractTests
{
    protected override Task<IMcpOAuthStore?> CreateStoreAsync()
        => Task.FromResult<IMcpOAuthStore?>(new InMemoryMcpOAuthStore());
}

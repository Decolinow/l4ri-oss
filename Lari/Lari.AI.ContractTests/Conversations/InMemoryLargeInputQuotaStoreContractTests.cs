using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Runtime.Agents.Files;
using Lari.AI.Runtime.Conversations.LargeInput;

namespace Lari.AI.ContractTests.Conversations;

/// <summary>The in-process quota store (counters in memory, cached in <c>usage.json</c> of a temporary workspace) satisfies the contract.</summary>
public sealed class InMemoryLargeInputQuotaStoreContractTests : LargeInputQuotaStoreContractTests
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "l4ri-quota-contract", Guid.NewGuid().ToString("N"));

    protected override Task<ILargeInputQuotaStore?> CreateStoreAsync()
        => Task.FromResult<ILargeInputQuotaStore?>(new LocalLargeInputQuotaStore(new LocalAgentWorkspaceDirectory(_root)));

    protected override ValueTask DisposeStoreAsync()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch (IOException) { }
        return ValueTask.CompletedTask;
    }
}

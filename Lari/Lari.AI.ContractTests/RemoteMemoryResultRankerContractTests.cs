using Lari.AI.Core.Memory.Ports;
using Lari.AI.Distribution.Application;
using Lari.AI.Distribution.Contracts;
using Lari.AI.Distribution.Domain;
using Lari.AI.Distribution.Infrastructure.InMemory;
using Lari.AI.Distribution.Ports;
using Lari.AI.Distribution.Memory.Application;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Runtime.Memory.Ranking;
using Lari.AI.Runtime.Retrieval.Fusion;

namespace Lari.AI.ContractTests;

/// <summary>
/// Same <see cref="MemoryResultRankerContractTests"/> suite, run against
/// <see cref="RemoteMemoryResultRanker"/> over an in-process loopback client
/// that dispatches straight to a real <see cref="MemoryRankInvocationHandler"/>
/// wrapping the *same* <see cref="FusedMemoryRanker"/> instance as
/// <see cref="FusedMemoryRankerContractTests"/> — proving the remote path
/// returns identical results to the local path, the whole point of
/// distributing compute rather than behavior.
/// </summary>
public sealed class RemoteMemoryResultRankerContractTests : MemoryResultRankerContractTests
{
    private const string TargetName = "cluster-a";
    private const string ServiceToken = "contract-test-token";

    protected override IMemoryResultRanker CreateRanker()
    {
        var workerRanker = new FusedMemoryRanker(new ReciprocalRankFusion(), MemoryRankingStrategyKind.ReciprocalRankFusion);
        var handler = new MemoryRankInvocationHandler(workerRanker);
        var client = new LoopbackModuleInvocationClient(handler);

        var catalog = new InMemoryDistributionTargetCatalog();
        catalog.Register(new DistributionTarget(
            TargetName, "memory", new Uri("https://memory-worker-a:5443"),
            DistributionAuthMode.ServiceToken, ServiceToken, IsDefault: true, TimeSpan.FromSeconds(30)));
        var bindingStore = new InMemoryDistributionTenantBindingStore();

        return new RemoteMemoryResultRanker(TenantId, bindingStore, catalog, new TenantClaimSigner(), client);
    }

    private sealed class LoopbackModuleInvocationClient(IModuleInvocationHandler handler) : IModuleInvocationClient
    {
        public Task<ModuleInvocationResponse> InvokeAsync(
            DistributionTarget target, ModuleInvocationRequest request, CancellationToken cancellationToken = default)
            => handler.HandleAsync(request, cancellationToken);

        public IAsyncEnumerable<ModuleInvocationChunk> InvokeStreamAsync(
            DistributionTarget target, ModuleInvocationRequest request, CancellationToken cancellationToken = default)
            => handler.HandleStreamAsync(request, cancellationToken);
    }
}

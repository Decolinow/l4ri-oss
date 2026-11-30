using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Distribution.Application;
using Lari.AI.Distribution.Contracts;
using Lari.AI.Distribution.Domain;
using Lari.AI.Distribution.Infrastructure.InMemory;
using Lari.AI.Distribution.Ports;
using Lari.AI.Distribution.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Application;

namespace Lari.AI.ContractTests;

/// <summary>
/// Same <see cref="RagServiceContractTests"/> suite, run against
/// <see cref="RemoteRagService"/> over an in-process loopback client that
/// dispatches straight to a real <see cref="RetrievalInvocationHandler"/>
/// wrapping a <c>DefaultRagService</c> bound to the *same*
/// <see cref="RagServiceContractTests.VectorStore"/> instance — proving
/// the remote path returns identical results to the local path
/// (<see cref="DefaultRagServiceContractTests"/>), the whole point of
/// distributing compute rather than behavior.
/// </summary>
public sealed class RemoteRagServiceContractTests : RagServiceContractTests
{
    private const string TenantId = "tenant-contract";
    private const string TargetName = "cluster-a";
    private const string ServiceToken = "contract-test-token";

    protected override Task<IRagService?> CreateServiceAsync()
    {
        var workerRagService = new DefaultRagService(VectorStore, EmbeddingGenerator);
        var handler = new RetrievalInvocationHandler(workerRagService);
        var client = new LoopbackModuleInvocationClient(handler);

        var catalog = new InMemoryDistributionTargetCatalog();
        catalog.Register(new DistributionTarget(
            TargetName, "retrieval", new Uri("https://rag-worker-a:5443"),
            DistributionAuthMode.ServiceToken, ServiceToken, IsDefault: true, TimeSpan.FromSeconds(30)));
        var bindingStore = new InMemoryDistributionTenantBindingStore();

        IRagService service = new RemoteRagService(TenantId, bindingStore, catalog, new TenantClaimSigner(), client);
        return Task.FromResult<IRagService?>(service);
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

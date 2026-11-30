using Lari.AI.Storage.Ports;
using Lari.AI.Storage.Tests.ContractTests;
using Lari.AI.Storage.Tests.Support;

namespace Lari.AI.Storage.Tests;

/// <summary>
/// Runs the <see cref="ObjectStorageContractTests"/> suite against the
/// in-memory <see cref="InMemoryObjectStorage"/>, so the contract suite is
/// exercised by the default `dotnet test` run without any backing
/// infrastructure (mirrors the in-memory contract-test precedent in
/// <c>Lari.AI.ContractTests</c>).
/// </summary>
public sealed class InMemoryObjectStorageContractTests : ObjectStorageContractTests
{
    protected override Task<IObjectStorage?> CreateStorageAsync()
        => Task.FromResult<IObjectStorage?>(new InMemoryObjectStorage("storage-inmemory"));
}

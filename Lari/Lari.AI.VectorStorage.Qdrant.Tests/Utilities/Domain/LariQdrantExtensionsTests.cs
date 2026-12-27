using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.VectorStorage.Qdrant.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.VectorStorage.Qdrant.Tests.Utilities.Domain;

/// <summary>
/// Phase 6.4 (the distribution contract §6.4):
/// <c>AddLariQdrantVectorStore</c>'s optional <c>name</c> parameter registers
/// additional, independently-scaled Qdrant clusters as named modules while the
/// unnamed (canonical <c>"qdrant"</c>) registration keeps today's
/// single-instance behavior.
/// </summary>
public sealed class LariQdrantExtensionsTests
{
    [Fact]
    public void AddLariQdrantVectorStore_DefaultName_PreservesCanonicalSingleInstanceBehavior()
    {
        var services = new ServiceCollection();
        services.AddLariQdrantVectorStore(host: "qdrant-primary.example.com", port: 6334);

        using var provider = services.BuildServiceProvider();

        // Canonical instance keeps the eager default IVectorStore the resolver
        // falls back to when nothing is bound, plus exactly one descriptor and
        // one factory for the "qdrant" module.
        Assert.NotNull(provider.GetService<IVectorStore>());
        var factory = Assert.IsAssignableFrom<IVectorStoreFactory>(provider.GetService<IVectorStoreFactory>());
        Assert.Equal("qdrant", factory.ModuleName);

        var descriptor = Assert.Single(provider.GetServices<ModuleDescriptor>());
        Assert.Equal("qdrant", descriptor.Name);
        Assert.Equal(ModuleCategory.VectorStorage, descriptor.Category);
        Assert.Equal("Qdrant", descriptor.DisplayName);
        // Canonical declared defaults stay static regardless of the wired args.
        Assert.Equal("localhost", Assert.Single(descriptor.Parameters, p => p.Name == "Host").DefaultValue);
    }

    [Fact]
    public void TheCanonicalModule_BuildsItsStoreFromTheWiredEndpoint_WhileTheDeclaredDefaultsStand()
    {
        var factory = new QdrantVectorStoreFactory(
            "qdrant", new QdrantConnection("qdrant-primary.example.com", 6444, Https: true, ApiKey: "test-only-key"));
        var declared = new Dictionary<string, string> { ["Host"] = "localhost", ["Port"] = "6334", ["Https"] = "true" };

        var wired = factory.ResolveConnection(declared);
        Assert.Equal(("qdrant-primary.example.com", 6444, true, "test-only-key"), (wired.Host, wired.Port, wired.Https, wired.ApiKey));

        var chosen = factory.ResolveConnection(new Dictionary<string, string>(declared) { ["Host"] = "qdrant-other.example.com" });
        Assert.Equal(("qdrant-other.example.com", 6334, (string?)null), (chosen.Host, chosen.Port, chosen.ApiKey));
    }

    [Fact]
    public void AddLariQdrantVectorStore_NamedRegistrations_RegisterIndependentFactoriesAndDescriptors()
    {
        var services = new ServiceCollection();
        services.AddLariQdrantVectorStore(host: "qdrant-east.example.com", port: 6334, name: "qdrant-rag-a");
        services.AddLariQdrantVectorStore(host: "qdrant-west.example.com", port: 6334, name: "qdrant-memory-a");

        using var provider = services.BuildServiceProvider();

        // Named-only registrations must NOT claim the eager default IVectorStore.
        Assert.Null(provider.GetService<IVectorStore>());

        var factories = provider.GetServices<IVectorStoreFactory>()
            .OrderBy(factory => factory.ModuleName, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(2, factories.Length);
        Assert.Equal(new[] { "qdrant-memory-a", "qdrant-rag-a" }, factories.Select(factory => factory.ModuleName));

        var descriptors = provider.GetServices<ModuleDescriptor>()
            .OrderBy(descriptor => descriptor.Name, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(2, descriptors.Length);
        Assert.Equal(new[] { "qdrant-memory-a", "qdrant-rag-a" }, descriptors.Select(descriptor => descriptor.Name));
        Assert.All(descriptors, descriptor => Assert.Equal(ModuleCategory.VectorStorage, descriptor.Category));
        Assert.Contains(descriptors, descriptor => descriptor.DisplayName == "Qdrant (qdrant-rag-a)");

        // Named descriptors declare the wired endpoint as the default so the
        // tenant-aware resolver can build the cluster from module config alone.
        var rag = Assert.Single(descriptors, descriptor => descriptor.Name == "qdrant-rag-a");
        Assert.Equal("qdrant-east.example.com", Assert.Single(rag.Parameters, p => p.Name == "Host").DefaultValue);
        var memory = Assert.Single(descriptors, descriptor => descriptor.Name == "qdrant-memory-a");
        Assert.Equal("qdrant-west.example.com", Assert.Single(memory.Parameters, p => p.Name == "Host").DefaultValue);
    }

    [Fact]
    public void AddLariQdrantVectorStore_ExplicitQdrantName_IsTreatedAsCanonical()
    {
        var services = new ServiceCollection();
        services.AddLariQdrantVectorStore(name: "qdrant");

        using var provider = services.BuildServiceProvider();

        Assert.NotNull(provider.GetService<IVectorStore>());
        Assert.Single(provider.GetServices<IVectorStoreFactory>());
        Assert.Equal("qdrant", Assert.Single(provider.GetServices<IVectorStoreFactory>()).ModuleName);
    }
}

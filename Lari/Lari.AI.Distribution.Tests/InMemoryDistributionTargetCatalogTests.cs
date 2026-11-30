using Lari.AI.Distribution.Domain;
using Lari.AI.Distribution.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Distribution.Tests;

public sealed class InMemoryDistributionTargetCatalogTests
{
    [Fact]
    public void TryGet_resolves_a_registered_target()
    {
        var catalog = new InMemoryDistributionTargetCatalog();
        var target = ClusterA();
        catalog.Register(target);

        Assert.True(catalog.TryGet("retrieval", "cluster-a", out var resolved));
        Assert.Equal(target, resolved);
    }

    [Fact]
    public void TryGet_returns_false_for_a_dangling_name()
    {
        var catalog = new InMemoryDistributionTargetCatalog();

        Assert.False(catalog.TryGet("retrieval", "does-not-exist", out _));
    }

    [Fact]
    public void GetDefault_returns_the_target_marked_IsDefault()
    {
        var catalog = new InMemoryDistributionTargetCatalog();
        catalog.Register(ClusterA());
        catalog.Register(ClusterB());

        var result = catalog.GetDefault("retrieval");

        Assert.NotNull(result);
        Assert.Equal("cluster-a", result!.Name);
    }

    [Fact]
    public void List_returns_only_targets_for_the_requested_capability()
    {
        var catalog = new InMemoryDistributionTargetCatalog();
        catalog.Register(ClusterA());
        catalog.Register(ClusterB());
        catalog.Register(new DistributionTarget(
            "memory-cluster-a", "memory", new Uri("https://memory-worker-a:5443"),
            DistributionAuthMode.ServiceToken, "token", IsDefault: true, TimeSpan.FromSeconds(30)));

        var result = catalog.List("retrieval");

        Assert.Equal(2, result.Count);
    }

    [Fact]
    public void Register_rejects_a_second_default_target_for_the_same_capability()
    {
        var catalog = new InMemoryDistributionTargetCatalog();
        catalog.Register(ClusterA());

        var secondDefault = new DistributionTarget(
            "cluster-c", "retrieval", new Uri("https://rag-worker-c:5443"),
            DistributionAuthMode.ServiceToken, "token-c", IsDefault: true, TimeSpan.FromSeconds(30));

        Assert.Throws<InvalidOperationException>(() => catalog.Register(secondDefault));
        Assert.False(catalog.TryGet("retrieval", "cluster-c", out _));
    }

    [Fact]
    public void Register_rejects_a_duplicate_name_for_the_same_capability()
    {
        var catalog = new InMemoryDistributionTargetCatalog();
        catalog.Register(ClusterA());

        Assert.Throws<InvalidOperationException>(() => catalog.Register(ClusterA()));
    }

    private static DistributionTarget ClusterA()
        => new(
            "cluster-a", "retrieval", new Uri("https://rag-worker-a:5443"),
            DistributionAuthMode.ServiceToken, "token-a", IsDefault: true, TimeSpan.FromSeconds(30));

    private static DistributionTarget ClusterB()
        => new(
            "cluster-b", "retrieval", new Uri("https://rag-worker-b:5443"),
            DistributionAuthMode.ServiceToken, "token-b", IsDefault: false, TimeSpan.FromSeconds(30));
}

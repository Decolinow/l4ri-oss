using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Infrastructure;
using Lari.AI.Storage.Ports;
using Lari.AI.Storage.Tests.Support;
using Xunit;

namespace Lari.AI.Storage.Tests.Infrastructure;

public sealed class StorageProviderRegistryTests
{
    private static StorageProviderRegistry Create(params IObjectStorage[] providers)
        => new(providers, TestLayout.Options());

    private static StorageProviderRegistry Create(
        IObjectStorage[] providers,
        params (string Key, string Value)[] settings)
        => new(providers, TestLayout.Options(settings));

    [Fact]
    public void TryGet_WhenProviderRegistered_ReturnsIt()
    {
        var registry = Create(new InMemoryObjectStorage("storage-local"));

        Assert.Equal("storage-local", registry.TryGet("storage-local")!.ProviderName);
    }

    [Fact]
    public void TryGet_WhenProviderUnknown_ReturnsNull()
    {
        var registry = Create(new InMemoryObjectStorage("storage-local"));

        Assert.Null(registry.TryGet("storage-amazon"));
    }

    [Fact]
    public void TryGet_IsCaseInsensitive()
    {
        var registry = Create(new InMemoryObjectStorage("storage-local"));

        Assert.Equal("storage-local", registry.TryGet("Storage-Local")!.ProviderName);
    }

    [Fact]
    public void All_ReturnsEveryRegisteredProvider()
    {
        var registry = Create(new InMemoryObjectStorage("storage-local"), new InMemoryObjectStorage("storage-other"));

        Assert.Equal(2, registry.All.Count);
        Assert.Contains(registry.All, p => p.ProviderName == "storage-local");
        Assert.Contains(registry.All, p => p.ProviderName == "storage-other");
    }

    [Fact]
    public async Task DuplicateName_LastRegistrationWins()
    {
        var first = new InMemoryObjectStorage("storage-local");
        var second = new InMemoryObjectStorage("storage-local");
        var registry = Create(first, second);

        await registry.TryGet("storage-local")!.PutAsync(
            new StoredObject("a.bin", [1], "application/octet-stream", 1), TestContext.Current.CancellationToken);

        Assert.Single(registry.All);
        Assert.False(await first.ExistsAsync("a.bin", TestContext.Current.CancellationToken));
        Assert.True(await second.ExistsAsync("a.bin", TestContext.Current.CancellationToken));
    }

    [Fact]
    public void NoProviders_AllEmptyAndLookupNull()
    {
        var registry = Create();

        Assert.Empty(registry.All);
        Assert.Null(registry.TryGet("storage-local"));
    }

    [Fact]
    public async Task BasePath_IsAppliedToTheProviderOfThatName_AndHidesTheMarker()
    {
        var local = new InMemoryObjectStorage("storage-local");
        var s3 = new InMemoryObjectStorage("aws-s3");
        var registry = Create([local, s3], ("Modules:storage:local:BasePath", "lari/prod/"));
        var ct = TestContext.Current.CancellationToken;

        var key = await registry.TryGet("storage-local")!.PutAsync(
            new StoredObject("a/b.bin", [1, 2], "application/octet-stream", 2), ct);
        await registry.TryGet("aws-s3")!.PutAsync(new StoredObject("a/b.bin", [3], "application/octet-stream", 1), ct);
        await local.PutAsync(new StoredObject("lari/prod/.lari-storage-layout.json", [1], "application/json", 1), ct);

        Assert.Equal("a/b.bin", key);
        Assert.True(await local.ExistsAsync("lari/prod/a/b.bin", ct));
        Assert.True(await s3.ExistsAsync("a/b.bin", ct));
        Assert.Equal(["a/b.bin"], await registry.TryGet("storage-local")!.ListAsync(null, ct));
    }

    [Fact]
    public void InvalidBasePath_FailsAtConstructionNamingTheSetting()
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            Create([new InMemoryObjectStorage("storage-local")], ("Modules:storage:local:BasePath", "../x")));

        Assert.Contains("Modules:storage:local:BasePath", ex.Message);
    }
}

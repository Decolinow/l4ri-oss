using Lari.AI.Core.Modules.Domain;
using Lari.AI.Storage.Application;
using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Infrastructure;
using Lari.AI.Storage.Tests.Support;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Storage.Tests.Application;

public sealed class StorageUsageResolverTenantPrefixTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static (StorageUsageResolver Resolver, InMemoryObjectStorage Raw) Create(params (string Key, string Value)[] settings)
    {
        var raw = new InMemoryObjectStorage("storage-local");
        var options = TestLayout.Options(settings);
        var enablement = new FakeModuleEnablementStore();
        foreach (var tenant in new[] { "tenant-a", "tenant-b", "a/b" })
        {
            enablement.Set(new ModuleEnablementRecord(tenant, "storage-local", true, DateTimeOffset.UtcNow, "test"));
        }

        var resolver = new StorageUsageResolver(
            new ConfigurationBuilder().Build(),
            new StorageProviderRegistry([raw], options),
            new FakeModuleRegistry(new ModuleDescriptor("storage-local", ModuleCategory.Storage, "local")),
            enablement,
            new InMemoryStoragePreferenceStore(),
            new StorageLayoutVerifier([raw], options));
        return (resolver, raw);
    }

    [Fact]
    public async Task TwoTenants_WritingTheSameKey_NeverReadEachOthersObject()
    {
        var (resolver, raw) = Create();
        var a = await resolver.ResolveAsync("channel-media", "tenant-a", Ct);
        var b = await resolver.ResolveAsync("channel-media", "tenant-b", Ct);

        await a.PutAsync(new StoredObject("whatsapp/inbox/1", [1], "text/plain", 1), Ct);
        await b.PutAsync(new StoredObject("whatsapp/inbox/1", [2], "text/plain", 1), Ct);

        Assert.Equal([1], (await a.GetAsync("whatsapp/inbox/1", Ct))!.Content);
        Assert.Equal([2], (await b.GetAsync("whatsapp/inbox/1", Ct))!.Content);
        Assert.Equal(["whatsapp/inbox/1"], await a.ListAsync(null, Ct));
        Assert.True(await raw.ExistsAsync("tenant-a/whatsapp/inbox/1", Ct));
        Assert.True(await raw.ExistsAsync("tenant-b/whatsapp/inbox/1", Ct));
    }

    [Fact]
    public async Task ATenantWithAnUnsafeId_GetsAHashedFolder()
    {
        var (resolver, raw) = Create();
        var storage = await resolver.ResolveAsync("channel-media", "a/b", Ct);

        await storage.PutAsync(new StoredObject("x.bin", [1], "text/plain", 1), Ct);

        Assert.True(await raw.ExistsAsync($"{StorageTenantSegment.For("a/b")}/x.bin", Ct));
    }

    [Fact]
    public async Task BasePathAndTenantSegment_ComposeAndTheMarkerIsWritten()
    {
        var (resolver, raw) = Create(("Modules:storage:local:BasePath", "lari/prod"));
        var storage = await resolver.ResolveAsync("channel-media", "tenant-a", Ct);

        var key = await storage.PutAsync(new StoredObject("lari-media/1", [1], "text/plain", 1), Ct);

        Assert.Equal("lari-media/1", key);
        Assert.True(await raw.ExistsAsync("lari/prod/tenant-a/lari-media/1", Ct));
        Assert.True(await raw.ExistsAsync("lari/prod/.lari-storage-layout.json", Ct));
    }

    [Fact]
    public async Task TenantPrefixFalse_StoresDirectlyUnderTheRoot()
    {
        var (resolver, raw) = Create(("Modules:storage:TenantPrefix", "false"));
        var storage = await resolver.ResolveAsync("channel-media", "tenant-a", Ct);

        await storage.PutAsync(new StoredObject("a.bin", [1], "text/plain", 1), Ct);

        Assert.True(await raw.ExistsAsync("a.bin", Ct));
    }
}

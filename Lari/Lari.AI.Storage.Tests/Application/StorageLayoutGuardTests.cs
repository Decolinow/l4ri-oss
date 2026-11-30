using Lari.AI.Core.Modules.Domain;
using Lari.AI.Storage.Application;
using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Infrastructure;
using Lari.AI.Storage.Tests.Support;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Storage.Tests.Application;

public sealed class StorageLayoutGuardTests
{
    private const string MarkerKey = ".lari-storage-layout.json";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static StoredObject Obj(string key) => new(key, [1], "application/octet-stream", 1);

    private static StorageLayoutVerifier Verifier(InMemoryObjectStorage raw, params (string Key, string Value)[] settings)
        => new([raw], TestLayout.Options(settings));

    [Fact]
    public async Task FreshStore_ResolvesAutoToOn_AndWritesTheMarker()
    {
        var raw = new InMemoryObjectStorage("storage-local");

        var layout = await Verifier(raw).EnsureAsync("storage-local", Ct);

        Assert.True(layout.TenantPrefix);
        var marker = await StorageLayoutMarker.ReadAsync(raw, MarkerKey, Ct);
        Assert.NotNull(marker);
        Assert.True(marker.TenantPrefix);
        Assert.Equal(string.Empty, marker.BasePath);
    }

    [Fact]
    public async Task BasePath_PutsTheMarkerUnderTheBasePath()
    {
        var raw = new InMemoryObjectStorage("aws-s3");

        var layout = await Verifier(raw, ("Modules:storage:aws-s3:BasePath", "lari/prod")).EnsureAsync("aws-s3", Ct);

        Assert.Equal("lari/prod", layout.BasePath);
        Assert.True(await raw.ExistsAsync("lari/prod/" + MarkerKey, Ct));
    }

    [Fact]
    public async Task MarkerPresentAndEqual_Starts_AndAutoTakesTheMarkerValue()
    {
        var raw = new InMemoryObjectStorage("storage-local");
        await new StorageLayoutMarker(1, string.Empty, false).WriteAsync(raw, MarkerKey, Ct);
        await raw.PutAsync(Obj("legacy/a.bin"), Ct);

        var auto = await Verifier(raw).EnsureAsync("storage-local", Ct);
        var explicitOff = await Verifier(raw, ("Modules:storage:TenantPrefix", "false")).EnsureAsync("storage-local", Ct);

        Assert.False(auto.TenantPrefix);
        Assert.False(explicitOff.TenantPrefix);
    }

    [Fact]
    public async Task MarkerDisagreeingWithTheConfiguration_FailsWithTheRestoreText()
    {
        var raw = new InMemoryObjectStorage("storage-local");
        await new StorageLayoutMarker(1, string.Empty, true).WriteAsync(raw, MarkerKey, Ct);

        var ex = await Assert.ThrowsAsync<StorageLayoutException>(() =>
            Verifier(raw, ("Modules:storage:TenantPrefix", "false")).EnsureAsync("storage-local", Ct));

        Assert.Contains("was initialised with TenantPrefix=true", ex.Message);
        Assert.Contains("configuration says TenantPrefix=false", ex.Message);
        Assert.Contains("Objects are not moved by Lari", ex.Message);
        Assert.Contains("delete " + MarkerKey, ex.Message);
    }

    [Fact]
    public async Task ExistingObjectsWithoutMarker_AndAuto_FailNamingTheFirstKeyAndTheSettings()
    {
        var raw = new InMemoryObjectStorage("storage-local");
        await raw.PutAsync(Obj("whatsapp/inbox/1"), Ct);

        var ex = await Assert.ThrowsAsync<StorageLayoutException>(() => Verifier(raw).EnsureAsync("storage-local", Ct));

        Assert.Contains("'whatsapp/inbox/1'", ex.Message);
        Assert.Contains("Modules:storage:local:BasePath", ex.Message);
        Assert.Contains("Modules:storage:TenantPrefix=false", ex.Message);
        Assert.Contains("Modules:storage:local:IgnoreExistingObjects=true", ex.Message);
        Assert.Contains("Lari does not move objects", ex.Message);
        Assert.False(await raw.ExistsAsync(MarkerKey, Ct));
    }

    [Fact]
    public async Task ANewBasePathOnAnInstallThatHasData_IsRefused()
    {
        var raw = new InMemoryObjectStorage("aws-s3");
        await raw.PutAsync(Obj("old/a.bin"), Ct);

        await Assert.ThrowsAsync<StorageLayoutException>(() =>
            Verifier(raw, ("Modules:storage:aws-s3:BasePath", "lari")).EnsureAsync("aws-s3", Ct));
    }

    [Fact]
    public async Task TenantPrefixFalseAndEmptyBasePath_StartsAndWritesTheMarker()
    {
        var raw = new InMemoryObjectStorage("storage-local");
        await raw.PutAsync(Obj("old/a.bin"), Ct);

        var layout = await Verifier(raw, ("Modules:storage:TenantPrefix", "false")).EnsureAsync("storage-local", Ct);

        Assert.False(layout.TenantPrefix);
        Assert.True(await raw.ExistsAsync(MarkerKey, Ct));
    }

    [Fact]
    public async Task IgnoreExistingObjects_Starts()
    {
        var raw = new InMemoryObjectStorage("storage-local");
        await raw.PutAsync(Obj("shared/a.bin"), Ct);

        var layout = await Verifier(raw, ("Modules:storage:local:IgnoreExistingObjects", "true")).EnsureAsync("storage-local", Ct);

        Assert.True(layout.TenantPrefix);
        Assert.True(await raw.ExistsAsync(MarkerKey, Ct));
    }

    [Fact]
    public async Task ARefusalIsNotCached_SoAFixedStoreStarts()
    {
        var raw = new InMemoryObjectStorage("storage-local");
        await raw.PutAsync(Obj("a.bin"), Ct);
        var verifier = Verifier(raw);
        await Assert.ThrowsAsync<StorageLayoutException>(() => verifier.EnsureAsync("storage-local", Ct));

        await raw.DeleteAsync("a.bin", Ct);

        Assert.True((await verifier.EnsureAsync("storage-local", Ct)).TenantPrefix);
    }

    [Fact]
    public async Task Guard_ChecksTheDefaultAndBoundProviders_AndRefusesToStart()
    {
        var local = new InMemoryObjectStorage("storage-local");
        var s3 = new InMemoryObjectStorage("aws-s3");
        var other = new InMemoryObjectStorage("azure-blob");
        await s3.PutAsync(Obj("legacy.bin"), Ct);
        await other.PutAsync(Obj("legacy.bin"), Ct); // not named by the host: checked lazily, not at start
        var options = TestLayout.Options();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Modules:storage:Bindings:usage-export"] = "aws-s3" })
            .Build();
        var registry = new StorageProviderRegistry([local, s3, other], options);
        var guard = new StorageLayoutGuard(configuration, registry, new StorageLayoutVerifier([local, s3, other], options));

        var ex = await Assert.ThrowsAsync<StorageLayoutException>(() => guard.StartAsync(Ct));

        Assert.Contains("aws-s3", ex.Message);
        Assert.True(await local.ExistsAsync(MarkerKey, Ct));
        Assert.False(await other.ExistsAsync(MarkerKey, Ct));
    }

    [Fact]
    public async Task TenantPreferenceProvider_IsVerifiedLazily_AtResolve_WithTheSameText()
    {
        var local = new InMemoryObjectStorage("storage-local");
        var other = new InMemoryObjectStorage("storage-other");
        await other.PutAsync(Obj("legacy.bin"), Ct);
        var options = TestLayout.Options();
        var preferences = new InMemoryStoragePreferenceStore();
        await preferences.UpsertAsync(new StoragePreferenceRecord("t1", "channel-media", "storage-other", DateTimeOffset.UtcNow, "test"), Ct);
        var enablement = new FakeModuleEnablementStore();
        enablement.Set(new ModuleEnablementRecord("t1", "storage-other", true, DateTimeOffset.UtcNow, "test"));
        var resolver = new StorageUsageResolver(
            new ConfigurationBuilder().Build(),
            new StorageProviderRegistry([local, other], options),
            new FakeModuleRegistry(new ModuleDescriptor("storage-other", ModuleCategory.Storage, "other")),
            enablement,
            preferences,
            new StorageLayoutVerifier([local, other], options));

        var ex = await Assert.ThrowsAsync<StorageLayoutException>(() => resolver.ResolveAsync("channel-media", "t1", Ct));

        Assert.Contains("'legacy.bin'", ex.Message);
        Assert.Contains("Modules:storage:other:IgnoreExistingObjects=true", ex.Message);
    }
}

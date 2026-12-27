using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Storage.Application;
using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Infrastructure;
using Lari.AI.Storage.Ports;
using Lari.AI.Storage.Tests.Support;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Storage.Tests.Application;

public sealed class StorageUsageResolverTests
{
    private const string DefaultTenant = "tenant-storage-tests";

    [Fact]
    public async Task ResolveAsync_WhenNoConfig_DefaultsToStorageLocal()
    {
        var (resolver, enablement, _) = CreateResolver([new InMemoryObjectStorage("storage-local")]);
        EnableModule(enablement, "storage-local");

        var storage = await resolver.ResolveAsync("channel-media", DefaultTenant, TestContext.Current.CancellationToken);

        Assert.NotNull(storage);
        Assert.Equal("storage-local", storage.ProviderName);
    }

    [Fact]
    public async Task ResolveAsync_BindingWinsOverDefault()
    {
        var storageLocal = new InMemoryObjectStorage("storage-local");
        var storageOther = new InMemoryObjectStorage("storage-other");
        var (resolver, enablement, _) = CreateResolver(
            [storageLocal, storageOther],
            config:
            [
                ("Modules:storage:DefaultProvider", "storage-local"),
                ("Modules:storage:Bindings:channel-media", "storage-other"),
            ]);
        EnableModule(enablement, "storage-other");

        var storage = await resolver.ResolveAsync("channel-media", DefaultTenant, TestContext.Current.CancellationToken);

        AssertSame(storageOther, storage);
    }

    [Fact]
    public async Task ResolveAsync_DocumentedPascalCaseBinding_IsHonored()
    {
        // the storage guide documents the binding key as Bindings:ChannelMedia
        // while the runtime usage id is lower-kebab (channel-media); a host
        // following the docs must not silently fall back to the default.
        var storageLocal = new InMemoryObjectStorage("storage-local");
        var storageOther = new InMemoryObjectStorage("storage-other");
        var (resolver, enablement, _) = CreateResolver(
            [storageLocal, storageOther],
            config:
            [
                ("Modules:storage:DefaultProvider", "storage-local"),
                ("Modules:storage:Bindings:ChannelMedia", "storage-other"),
            ]);
        EnableModule(enablement, "storage-other");

        var storage = await resolver.ResolveAsync("channel-media", DefaultTenant, TestContext.Current.CancellationToken);

        AssertSame(storageOther, storage);
    }

    [Fact]
    public async Task ResolveAsync_ProviderNameWithSurroundingWhitespace_IsTrimmed()
    {
        // config values are trimmed/normalized — " storage-other " must not
        // fail the registry lookup (unknown-name exception).
        var storageLocal = new InMemoryObjectStorage("storage-local");
        var storageOther = new InMemoryObjectStorage("storage-other");
        var (resolver, enablement, _) = CreateResolver(
            [storageLocal, storageOther],
            config:
            [
                ("Modules:storage:DefaultProvider", " storage-other "),
                ("Modules:storage:Bindings:channel-media", " storage-other "),
            ]);
        EnableModule(enablement, "storage-other");

        var storage = await resolver.ResolveAsync("channel-media", DefaultTenant, TestContext.Current.CancellationToken);

        AssertSame(storageOther, storage);
    }

    [Fact]
    public async Task ResolveAsync_DefaultProviderWhitespaceOnly_FallsBackToStorageLocal()
    {
        var (resolver, enablement, _) = CreateResolver(
            [new InMemoryObjectStorage("storage-local")],
            config: [("Modules:storage:DefaultProvider", "   ")]);
        EnableModule(enablement, "storage-local");

        var storage = await resolver.ResolveAsync("channel-media", DefaultTenant, TestContext.Current.CancellationToken);

        Assert.Equal("storage-local", storage.ProviderName);
    }

    [Fact]
    public async Task ResolveAsync_PreCancelledToken_ThrowsOperationCanceled()
    {
        // cancellation is honored beyond the enablement store await.
        var (resolver, _, _) = CreateResolver([new InMemoryObjectStorage("storage-local")]);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => resolver.ResolveAsync("channel-media", DefaultTenant, cts.Token));
    }

    [Fact]
    public async Task ResolveAsync_DefaultProviderConfig_IsUsedWhenNoBinding()
    {
        var storageLocal = new InMemoryObjectStorage("storage-local");
        var storageOther = new InMemoryObjectStorage("storage-other");
        var (resolver, enablement, _) = CreateResolver(
            [storageLocal, storageOther],
            config: [("Modules:storage:DefaultProvider", "storage-other")]);
        EnableModule(enablement, "storage-other");

        var storage = await resolver.ResolveAsync("channel-media", DefaultTenant, TestContext.Current.CancellationToken);

        AssertSame(storageOther, storage);
    }

    [Fact]
    public async Task ResolveAsync_UnknownProvider_ThrowsStorageProviderNotConfigured()
    {
        var (resolver, _, _) = CreateResolver(
            [new InMemoryObjectStorage("storage-local")],
            config: [("Modules:storage:Bindings:channel-media", "storage-missing")]);

        var ex = await Assert.ThrowsAsync<StorageProviderNotConfiguredException>(
            () => resolver.ResolveAsync("channel-media", DefaultTenant, TestContext.Current.CancellationToken));

        Assert.Equal("storage-missing", ex.ProviderName);
    }

    [Fact]
    public async Task ResolveAsync_NoProviderWired_ThrowsStorageProviderNotConfigured()
    {
        var (resolver, _, _) = CreateResolver();

        var ex = await Assert.ThrowsAsync<StorageProviderNotConfiguredException>(
            () => resolver.ResolveAsync("channel-media", DefaultTenant, TestContext.Current.CancellationToken));

        Assert.Equal(StorageUsageResolver.DefaultProviderName, ex.ProviderName);
    }

    [Fact]
    public async Task ResolveAsync_ProviderRegisteredButDescriptorMissing_ThrowsStorageProviderNotConfigured()
    {
        var provider = new InMemoryObjectStorage("storage-local");
        var (resolver, _, _) = CreateResolver(
            [provider],
            registerDescriptor: false);

        await Assert.ThrowsAsync<StorageProviderNotConfiguredException>(
            () => resolver.ResolveAsync("channel-media", DefaultTenant, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ResolveAsync_DisabledProvider_ThrowsModuleNotEnabled()
    {
        var (resolver, _, _) = CreateResolver([new InMemoryObjectStorage("storage-local")]);

        var ex = await Assert.ThrowsAsync<ModuleNotEnabledException>(
            () => resolver.ResolveAsync("channel-media", DefaultTenant, TestContext.Current.CancellationToken));

        Assert.Equal("storage-local", ex.ModuleName);
    }

    [Fact]
    public async Task ResolveAsync_EnabledProvider_Resolves()
    {
        var provider = new InMemoryObjectStorage("storage-local");
        var (resolver, enablement, _) = CreateResolver([provider]);
        EnableModule(enablement, "storage-local");

        var storage = await resolver.ResolveAsync("channel-media", DefaultTenant, TestContext.Current.CancellationToken);

        AssertSame(provider, storage);
    }

    [Fact]
    public async Task ResolveAsync_BlankUsage_ThrowsArgument()
    {
        var (resolver, _, _) = CreateResolver([new InMemoryObjectStorage("storage-local")]);

        await Assert.ThrowsAsync<ArgumentException>(
            () => resolver.ResolveAsync("  ", DefaultTenant, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ResolveAsync_BlankTenant_ThrowsArgument()
    {
        var (resolver, _, _) = CreateResolver([new InMemoryObjectStorage("storage-local")]);

        await Assert.ThrowsAsync<ArgumentException>(
            () => resolver.ResolveAsync("channel-media", "  ", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ResolveAsync_TenantPreference_WinsOverHostBinding()
    {
        // a tenant override must win over the host binding — the
        // whole point is letting a tenant pick a different provider without
        // a host config change.
        var storageLocal = new InMemoryObjectStorage("storage-local");
        var storageOther = new InMemoryObjectStorage("storage-other");
        var preferenceStore = new InMemoryStoragePreferenceStore();
        await preferenceStore.UpsertAsync(new StoragePreferenceRecord(
            DefaultTenant, "channel-media", "storage-other", DateTimeOffset.UtcNow, "test"), TestContext.Current.CancellationToken);

        var (resolver, enablement, _) = CreateResolver(
            [storageLocal, storageOther],
            config: [("Modules:storage:Bindings:channel-media", "storage-local")],
            preferenceStore: preferenceStore);
        EnableModule(enablement, "storage-other");

        var storage = await resolver.ResolveAsync("channel-media", DefaultTenant, TestContext.Current.CancellationToken);

        AssertSame(storageOther, storage);
    }

    [Fact]
    public async Task ResolveAsync_TenantPreference_ForDisabledProvider_ThrowsModuleNotEnabled()
    {
        // No silent fallback: a tenant override naming a disabled provider
        // gates exactly like a host binding would, not a silent skip to the
        // host default.
        var storageLocal = new InMemoryObjectStorage("storage-local");
        var storageOther = new InMemoryObjectStorage("storage-other");
        var preferenceStore = new InMemoryStoragePreferenceStore();
        await preferenceStore.UpsertAsync(new StoragePreferenceRecord(
            DefaultTenant, "channel-media", "storage-other", DateTimeOffset.UtcNow, "test"), TestContext.Current.CancellationToken);

        var (resolver, enablement, _) = CreateResolver(
            [storageLocal, storageOther],
            preferenceStore: preferenceStore);
        EnableModule(enablement, "storage-local");

        var ex = await Assert.ThrowsAsync<ModuleNotEnabledException>(
            () => resolver.ResolveAsync("channel-media", DefaultTenant, TestContext.Current.CancellationToken));

        Assert.Equal("storage-other", ex.ModuleName);
    }

    [Fact]
    public async Task ResolveAsync_NoTenantPreference_FallsBackToHostBinding()
    {
        var storageLocal = new InMemoryObjectStorage("storage-local");
        var storageOther = new InMemoryObjectStorage("storage-other");
        var (resolver, enablement, _) = CreateResolver(
            [storageLocal, storageOther],
            config: [("Modules:storage:Bindings:channel-media", "storage-other")]);
        EnableModule(enablement, "storage-other");

        var storage = await resolver.ResolveAsync("channel-media", DefaultTenant, TestContext.Current.CancellationToken);

        AssertSame(storageOther, storage);
    }

    [Fact]
    public void StorageUsages_NameTheSocialUsageAndKeepChannelMediaAsItsOnlyLegacyAlias()
    {
        Assert.Equal("social-media", StorageUsages.SocialMedia);
        Assert.Equal("channel-media", StorageUsages.ChannelMedia);
        Assert.Equal(["channel-media"], StorageUsages.GetLegacyAliases("social-media"));
        Assert.Empty(StorageUsages.GetLegacyAliases("channel-media"));
        Assert.Empty(StorageUsages.GetLegacyAliases("channel-store"));
    }

    [Fact]
    public async Task ResolveAsync_SocialMedia_UsesItsOwnBinding()
    {
        var storageLocal = new InMemoryObjectStorage("storage-local");
        var storageOther = new InMemoryObjectStorage("storage-other");
        var (resolver, enablement, _) = CreateResolver(
            [storageLocal, storageOther],
            config: [("Modules:storage:Bindings:SocialMedia", "storage-other")]);
        EnableModule(enablement, "storage-other");

        var storage = await resolver.ResolveAsync(StorageUsages.SocialMedia, DefaultTenant, TestContext.Current.CancellationToken);

        AssertSame(storageOther, storage);
    }

    [Fact]
    public async Task ResolveAsync_SocialMedia_FallsBackToAStoredChannelMediaPreference()
    {
        var storageLocal = new InMemoryObjectStorage("storage-local");
        var storageOther = new InMemoryObjectStorage("storage-other");
        var preferenceStore = new InMemoryStoragePreferenceStore();
        await preferenceStore.UpsertAsync(new StoragePreferenceRecord(
            DefaultTenant, "channel-media", "storage-other", DateTimeOffset.UtcNow, "test"), TestContext.Current.CancellationToken);
        var (resolver, enablement, _) = CreateResolver([storageLocal, storageOther], preferenceStore: preferenceStore);
        EnableModule(enablement, "storage-other");

        var storage = await resolver.ResolveAsync(StorageUsages.SocialMedia, DefaultTenant, TestContext.Current.CancellationToken);

        AssertSame(storageOther, storage);
    }

    [Theory]
    [InlineData("Modules:storage:Bindings:channel-media")]
    [InlineData("Modules:storage:Bindings:ChannelMedia")]
    public async Task ResolveAsync_SocialMedia_FallsBackToAChannelMediaHostBinding(string key)
    {
        var storageLocal = new InMemoryObjectStorage("storage-local");
        var storageOther = new InMemoryObjectStorage("storage-other");
        var (resolver, enablement, _) = CreateResolver([storageLocal, storageOther], config: [(key, "storage-other")]);
        EnableModule(enablement, "storage-other");

        var storage = await resolver.ResolveAsync(StorageUsages.SocialMedia, DefaultTenant, TestContext.Current.CancellationToken);

        AssertSame(storageOther, storage);
    }

    [Fact]
    public async Task ResolveAsync_WhenBothNamesHavePreferences_SocialMediaWins()
    {
        var storageLocal = new InMemoryObjectStorage("storage-local");
        var storageOther = new InMemoryObjectStorage("storage-other");
        var storageThird = new InMemoryObjectStorage("storage-third");
        var preferenceStore = new InMemoryStoragePreferenceStore();
        await preferenceStore.UpsertAsync(new StoragePreferenceRecord(
            DefaultTenant, "channel-media", "storage-other", DateTimeOffset.UtcNow, "test"), TestContext.Current.CancellationToken);
        await preferenceStore.UpsertAsync(new StoragePreferenceRecord(
            DefaultTenant, "social-media", "storage-third", DateTimeOffset.UtcNow, "test"), TestContext.Current.CancellationToken);
        var (resolver, enablement, _) = CreateResolver([storageLocal, storageOther, storageThird], preferenceStore: preferenceStore);
        EnableModule(enablement, "storage-other");
        EnableModule(enablement, "storage-third");

        var social = await resolver.ResolveAsync(StorageUsages.SocialMedia, DefaultTenant, TestContext.Current.CancellationToken);
        var channel = await resolver.ResolveAsync(StorageUsages.ChannelMedia, DefaultTenant, TestContext.Current.CancellationToken);

        AssertSame(storageThird, social);
        AssertSame(storageOther, channel);
    }

    [Fact]
    public async Task ResolveAsync_WhenBothNamesHaveHostBindings_SocialMediaWins()
    {
        var storageLocal = new InMemoryObjectStorage("storage-local");
        var storageOther = new InMemoryObjectStorage("storage-other");
        var storageThird = new InMemoryObjectStorage("storage-third");
        var (resolver, enablement, _) = CreateResolver(
            [storageLocal, storageOther, storageThird],
            config:
            [
                ("Modules:storage:Bindings:channel-media", "storage-other"),
                ("Modules:storage:Bindings:social-media", "storage-third"),
            ]);
        EnableModule(enablement, "storage-other");
        EnableModule(enablement, "storage-third");

        var social = await resolver.ResolveAsync(StorageUsages.SocialMedia, DefaultTenant, TestContext.Current.CancellationToken);
        var channel = await resolver.ResolveAsync(StorageUsages.ChannelMedia, DefaultTenant, TestContext.Current.CancellationToken);

        AssertSame(storageThird, social);
        AssertSame(storageOther, channel);
    }

    [Fact]
    public async Task ResolveAsync_ALegacyTenantPreference_StillBeatsANewHostBinding()
    {
        var storageLocal = new InMemoryObjectStorage("storage-local");
        var storageOther = new InMemoryObjectStorage("storage-other");
        var storageThird = new InMemoryObjectStorage("storage-third");
        var preferenceStore = new InMemoryStoragePreferenceStore();
        await preferenceStore.UpsertAsync(new StoragePreferenceRecord(
            DefaultTenant, "channel-media", "storage-other", DateTimeOffset.UtcNow, "test"), TestContext.Current.CancellationToken);
        var (resolver, enablement, _) = CreateResolver(
            [storageLocal, storageOther, storageThird],
            config: [("Modules:storage:Bindings:social-media", "storage-third")],
            preferenceStore: preferenceStore);
        EnableModule(enablement, "storage-other");
        EnableModule(enablement, "storage-third");

        var storage = await resolver.ResolveAsync(StorageUsages.SocialMedia, DefaultTenant, TestContext.Current.CancellationToken);

        AssertSame(storageOther, storage);
    }

    [Fact]
    public async Task ResolveAsync_ChannelMedia_NeverFallsBackToSocialMedia()
    {
        var storageLocal = new InMemoryObjectStorage("storage-local");
        var storageOther = new InMemoryObjectStorage("storage-other");
        var preferenceStore = new InMemoryStoragePreferenceStore();
        await preferenceStore.UpsertAsync(new StoragePreferenceRecord(
            DefaultTenant, "social-media", "storage-other", DateTimeOffset.UtcNow, "test"), TestContext.Current.CancellationToken);
        var (resolver, enablement, _) = CreateResolver(
            [storageLocal, storageOther],
            config: [("Modules:storage:Bindings:social-media", "storage-other")],
            preferenceStore: preferenceStore);
        EnableModule(enablement, "storage-local");

        var storage = await resolver.ResolveAsync(StorageUsages.ChannelMedia, DefaultTenant, TestContext.Current.CancellationToken);

        AssertSame(storageLocal, storage);
    }

    [Fact]
    public async Task ResolveAsync_SocialMedia_ThroughALegacyPreference_StillGatesOnEnablement()
    {
        var storageLocal = new InMemoryObjectStorage("storage-local");
        var storageOther = new InMemoryObjectStorage("storage-other");
        var preferenceStore = new InMemoryStoragePreferenceStore();
        await preferenceStore.UpsertAsync(new StoragePreferenceRecord(
            DefaultTenant, "channel-media", "storage-other", DateTimeOffset.UtcNow, "test"), TestContext.Current.CancellationToken);
        var (resolver, enablement, _) = CreateResolver([storageLocal, storageOther], preferenceStore: preferenceStore);
        EnableModule(enablement, "storage-local");

        var ex = await Assert.ThrowsAsync<ModuleNotEnabledException>(
            () => resolver.ResolveAsync(StorageUsages.SocialMedia, DefaultTenant, TestContext.Current.CancellationToken));

        Assert.Equal("storage-other", ex.ModuleName);
    }

    [Fact]
    public void Catalog_HasStableUniqueNamesAndCompleteDescriptions()
    {
        Assert.Equal(
            ["agent-files", "channel-media", "channel-store", "cli-sessions", "cli-workspace", "generated-media", "rag-sources", "social-media", "tool-output", "usage-export", "user-media"],
            StorageUsages.Known.Select(usage => usage.Usage));
        Assert.Equal(StorageUsages.Known.Count, StorageUsages.Known.Select(usage => usage.Usage).Distinct().Count());
        Assert.All(StorageUsages.Known, usage =>
        {
            Assert.False(string.IsNullOrWhiteSpace(usage.DisplayName));
            Assert.False(string.IsNullOrWhiteSpace(usage.Description));
            Assert.False(string.IsNullOrWhiteSpace(usage.WrittenBy));
            Assert.False(string.IsNullOrWhiteSpace(usage.Default));
            Assert.Equal(usage.Configurable, string.IsNullOrWhiteSpace(usage.Reason));
        });
        Assert.Equal(["channel-media", "channel-store", "generated-media", "rag-sources", "social-media", "usage-export", "user-media"], StorageUsages.Configurable.Select(usage => usage.Usage));
    }

    public static TheoryData<string> ConfigurableUsages => new(StorageUsages.Configurable.Select(usage => usage.Usage));

    [Theory]
    [MemberData(nameof(ConfigurableUsages))]
    public async Task EveryConfigurableUsage_WithNothingConfigured_ResolvesToStorageLocal(string usage)
    {
        var (resolver, enablement, _) = CreateResolver([new InMemoryObjectStorage("storage-local"), new InMemoryObjectStorage("storage-other")]);
        EnableModule(enablement, "storage-local");

        var storage = await resolver.ResolveAsync(usage, DefaultTenant, TestContext.Current.CancellationToken);

        Assert.Equal("storage-local", storage.ProviderName);
    }

    [Theory]
    [MemberData(nameof(ConfigurableUsages))]
    public async Task EveryConfigurableUsage_HonorsATenantPreferenceThenAHostBinding(string usage)
    {
        var local = new InMemoryObjectStorage("storage-local");
        var bound = new InMemoryObjectStorage("storage-bound");
        var preferred = new InMemoryObjectStorage("storage-preferred");
        var preferenceStore = new InMemoryStoragePreferenceStore();
        var (resolver, enablement, _) = CreateResolver(
            [local, bound, preferred],
            config: [($"Modules:storage:Bindings:{usage}", "storage-bound")],
            preferenceStore: preferenceStore);
        EnableModule(enablement, "storage-bound");
        EnableModule(enablement, "storage-preferred");

        AssertSame(bound, await resolver.ResolveAsync(usage, DefaultTenant, TestContext.Current.CancellationToken));

        await preferenceStore.UpsertAsync(new StoragePreferenceRecord(
            DefaultTenant, usage, "storage-preferred", DateTimeOffset.UtcNow, "test"), TestContext.Current.CancellationToken);

        AssertSame(preferred, await resolver.ResolveAsync(usage, DefaultTenant, TestContext.Current.CancellationToken));
        enablement.Set(new ModuleEnablementRecord("another-tenant", "storage-bound", IsEnabled: true, DateTimeOffset.UtcNow, UpdatedBy: "test"));
        AssertSame(bound, await resolver.ResolveAsync(usage, "another-tenant", TestContext.Current.CancellationToken));
    }

    [Fact]
    public void UsageNames_AreStoredInPreferencesAndBindingsSoTheyNeverChange()
    {
        Assert.Equal("channel-store", StorageUsages.ChannelStore);
        Assert.Equal("generated-media", StorageUsages.GeneratedMedia);
    }

    // the resolver returns a layered view (base path and tenant segment), so providers are compared by name.
    private static void AssertSame(IObjectStorage expected, IObjectStorage actual)
        => Assert.Equal(expected.ProviderName, actual.ProviderName);

    private static (IStorageUsageResolver Resolver, FakeModuleEnablementStore Enablement, IStorageProviderRegistry Registry) CreateResolver(
        InMemoryObjectStorage[]? providers = null,
        bool registerDescriptor = true,
        (string Key, string Value)[]? config = null,
        IStoragePreferenceStore? preferenceStore = null)
    {
        providers ??= [];
        config ??= [];

        var descriptors = registerDescriptor
            ? providers.Select(p => new ModuleDescriptor(p.ProviderName, ModuleCategory.Storage, p.ProviderName)).ToArray()
            : [];

        var layout = TestLayout.Options();
        var registry = new StorageProviderRegistry(providers, layout);
        var moduleRegistry = new FakeModuleRegistry(descriptors);
        var enablement = new FakeModuleEnablementStore();

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(config.Select(e => new KeyValuePair<string, string?>(e.Key, e.Value)))
            .Build();

        var resolver = new StorageUsageResolver(
            configuration,
            registry,
            moduleRegistry,
            enablement,
            preferenceStore ?? new InMemoryStoragePreferenceStore(),
            new StorageLayoutVerifier(providers, layout));
        return (resolver, enablement, registry);
    }

    private static void EnableModule(FakeModuleEnablementStore enablement, string moduleName)
        => enablement.Set(new ModuleEnablementRecord(
            DefaultTenant,
            moduleName,
            IsEnabled: true,
            DateTimeOffset.UtcNow,
            UpdatedBy: "test"));
}

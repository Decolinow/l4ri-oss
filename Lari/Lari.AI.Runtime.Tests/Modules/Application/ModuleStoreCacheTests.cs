using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Runtime.Modules.Application;
using Lari.AI.Runtime.Modules.DependencyInjection;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Runtime.Tests.Modules.Application;

public sealed class ModuleStoreCacheTests
{
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(5);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class CountingEnablementStore : IModuleEnablementStore
    {
        private readonly InMemoryModuleEnablementStore _inner = new();

        public int Gets { get; private set; }

        public int Lists { get; private set; }

        public Exception? FailNextGet { get; set; }

        public Func<Task>? BeforeGetReturns { get; set; }

        public async ValueTask<ModuleEnablementRecord> GetAsync(string tenantId, string moduleName, CancellationToken cancellationToken = default)
        {
            Gets++;
            if (FailNextGet is { } failure)
            {
                FailNextGet = null;
                throw failure;
            }

            var value = await _inner.GetAsync(tenantId, moduleName, cancellationToken);
            if (BeforeGetReturns is { } hook)
            {
                BeforeGetReturns = null;
                await hook();
            }

            return value;
        }

        public ValueTask<IReadOnlyList<ModuleEnablementRecord>> ListAsync(string tenantId, CancellationToken cancellationToken = default)
        {
            Lists++;
            return _inner.ListAsync(tenantId, cancellationToken);
        }

        public ValueTask UpsertAsync(ModuleEnablementRecord record, CancellationToken cancellationToken = default)
            => _inner.UpsertAsync(record, cancellationToken);
    }

    private sealed class CountingConfigStore : IModuleConfigStore
    {
        private readonly InMemoryModuleConfigStore _inner = new();

        public int Gets { get; private set; }

        public int Lists { get; private set; }

        public ValueTask<ModuleConfigValue?> GetAsync(string tenantId, string moduleName, string parameterName, CancellationToken cancellationToken = default)
        {
            Gets++;
            return _inner.GetAsync(tenantId, moduleName, parameterName, cancellationToken);
        }

        public ValueTask<IReadOnlyList<ModuleConfigValue>> ListAsync(string tenantId, string moduleName, CancellationToken cancellationToken = default)
        {
            Lists++;
            return _inner.ListAsync(tenantId, moduleName, cancellationToken);
        }

        public ValueTask UpsertAsync(ModuleConfigValue value, CancellationToken cancellationToken = default)
            => _inner.UpsertAsync(value, cancellationToken);
    }

    private static ModuleEnablementRecord Enabled(string tenant, string module, bool enabled)
        => new(tenant, module, enabled, DateTimeOffset.UtcNow, "test");

    private static ModuleConfigValue Config(string tenant, string module, string parameter, string value)
        => new(tenant, module, parameter, value, false, DateTimeOffset.UtcNow, "test");

    [Fact]
    public async Task Enablement_SecondReadWithinTheTtlIsServedFromTheCache()
    {
        var inner = new CountingEnablementStore();
        var store = new CachingModuleEnablementStore(inner, Ttl, new Clock());

        var first = await store.GetAsync("t1", "rag", Ct);
        var second = await store.GetAsync("t1", "rag", Ct);

        Assert.Equal(1, inner.Gets);
        Assert.Same(first, second);
    }

    [Fact]
    public async Task Enablement_ADifferentTenantOrModuleIsAMiss()
    {
        var inner = new CountingEnablementStore();
        var store = new CachingModuleEnablementStore(inner, Ttl, new Clock());

        await store.GetAsync("t1", "rag", Ct);
        await store.GetAsync("t2", "rag", Ct);
        await store.GetAsync("t1", "memory", Ct);

        Assert.Equal(3, inner.Gets);
    }

    [Fact]
    public async Task Enablement_AfterTheTtlTheStoreIsReadAgain()
    {
        var clock = new Clock();
        var inner = new CountingEnablementStore();
        var store = new CachingModuleEnablementStore(inner, Ttl, clock);
        await store.GetAsync("t1", "rag", Ct);

        clock.Advance(Ttl - TimeSpan.FromMilliseconds(1));
        await store.GetAsync("t1", "rag", Ct);
        Assert.Equal(1, inner.Gets);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        await store.GetAsync("t1", "rag", Ct);
        Assert.Equal(2, inner.Gets);
    }

    [Fact]
    public async Task Enablement_AWriteIsVisibleAtOnceAndOnlyEvictsItsTenant()
    {
        var inner = new CountingEnablementStore();
        var store = new CachingModuleEnablementStore(inner, Ttl, new Clock());
        Assert.False((await store.GetAsync("t1", "rag", Ct)).IsEnabled);
        await store.GetAsync("t2", "rag", Ct);

        await store.UpsertAsync(Enabled("t1", "rag", true), Ct);

        Assert.True((await store.GetAsync("t1", "rag", Ct)).IsEnabled);
        Assert.Equal(3, inner.Gets);
        await store.GetAsync("t2", "rag", Ct);
        Assert.Equal(3, inner.Gets); // t2 was not evicted
    }

    [Fact]
    public async Task Enablement_ADisableIsVisibleAtOnceThroughTheSameProcess()
    {
        var store = new CachingModuleEnablementStore(new CountingEnablementStore(), Ttl, new Clock());
        await store.UpsertAsync(Enabled("t1", "rag", true), Ct);
        Assert.True((await store.GetAsync("t1", "rag", Ct)).IsEnabled);

        await store.UpsertAsync(Enabled("t1", "rag", false), Ct);

        Assert.False((await store.GetAsync("t1", "rag", Ct)).IsEnabled);
    }

    [Fact]
    public async Task Enablement_TheListIsCachedAndEvictedByAWrite()
    {
        var inner = new CountingEnablementStore();
        var store = new CachingModuleEnablementStore(inner, Ttl, new Clock());

        await store.ListAsync("t1", Ct);
        await store.ListAsync("t1", Ct);
        Assert.Equal(1, inner.Lists);

        await store.UpsertAsync(Enabled("t1", "rag", true), Ct);
        var list = await store.ListAsync("t1", Ct);

        Assert.Equal(2, inner.Lists);
        Assert.Single(list);
    }

    [Fact]
    public async Task Enablement_AWriteWithAnotherSpellingOfTheTenantEvictsTheSameEntries()
    {
        // The in-memory store matches the tenant id without case: the cache must not keep serving the old value.
        var store = new CachingModuleEnablementStore(new InMemoryModuleEnablementStore(), Ttl, new Clock());
        Assert.False((await store.GetAsync("Tenant-1", "rag", Ct)).IsEnabled);

        await store.UpsertAsync(Enabled("tenant-1", "rag", true), Ct);

        Assert.True((await store.GetAsync("Tenant-1", "rag", Ct)).IsEnabled);
    }

    [Fact]
    public async Task Enablement_AFailedReadIsNotCached()
    {
        var inner = new CountingEnablementStore { FailNextGet = new InvalidOperationException("store down") };
        var store = new CachingModuleEnablementStore(inner, Ttl, new Clock());

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await store.GetAsync("t1", "rag", Ct));
        await store.GetAsync("t1", "rag", Ct);
        await store.GetAsync("t1", "rag", Ct);

        Assert.Equal(2, inner.Gets);
    }

    [Fact]
    public async Task Enablement_AReadThatStartedBeforeAWriteDoesNotRepopulateTheCacheWithTheOldValue()
    {
        var clock = new Clock();
        var inner = new CountingEnablementStore();
        var store = new CachingModuleEnablementStore(inner, Ttl, clock);
        // The read has loaded the old (disabled) value when the write lands, before the read returns.
        inner.BeforeGetReturns = async () => await store.UpsertAsync(Enabled("t1", "rag", true), Ct);

        var stale = await store.GetAsync("t1", "rag", Ct);
        var fresh = await store.GetAsync("t1", "rag", Ct);

        Assert.False(stale.IsEnabled);
        Assert.True(fresh.IsEnabled);
    }

    [Fact]
    public async Task Config_AnAbsentValueIsCachedToo()
    {
        var inner = new CountingConfigStore();
        var store = new CachingModuleConfigStore(inner, Ttl, new Clock());

        Assert.Null(await store.GetAsync("t1", "openai", "ApiKey", Ct));
        Assert.Null(await store.GetAsync("t1", "openai", "ApiKey", Ct));

        Assert.Equal(1, inner.Gets);
    }

    [Fact]
    public async Task Config_AWriteEvictsTheTenantsValuesAndLists()
    {
        var inner = new CountingConfigStore();
        var store = new CachingModuleConfigStore(inner, Ttl, new Clock());
        Assert.Null(await store.GetAsync("t1", "openai", "Model", Ct));
        Assert.Empty(await store.ListAsync("t1", "openai", Ct));

        await store.UpsertAsync(Config("t1", "openai", "Model", "gpt"), Ct);

        Assert.Equal("gpt", (await store.GetAsync("t1", "openai", "Model", Ct))!.Value);
        Assert.Single(await store.ListAsync("t1", "openai", Ct));
        Assert.Equal(2, inner.Gets);
        Assert.Equal(2, inner.Lists);
    }

    [Fact]
    public async Task Config_ParameterNamesAreMatchedExactly()
    {
        var inner = new CountingConfigStore();
        var store = new CachingModuleConfigStore(inner, Ttl, new Clock());

        await store.GetAsync("t1", "openai", "Model", Ct);
        await store.GetAsync("t1", "openai", "model", Ct);

        Assert.Equal(2, inner.Gets);
    }

    [Fact]
    public async Task Config_AfterTheTtlTheStoreIsReadAgain()
    {
        var clock = new Clock();
        var inner = new CountingConfigStore();
        var store = new CachingModuleConfigStore(inner, Ttl, clock);
        await store.GetAsync("t1", "openai", "Model", Ct);

        clock.Advance(Ttl);
        await store.GetAsync("t1", "openai", "Model", Ct);

        Assert.Equal(2, inner.Gets);
    }

    [Fact]
    public void TheTtlMustBePositive()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new CachingModuleEnablementStore(new InMemoryModuleEnablementStore(), TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CachingModuleConfigStore(new InMemoryModuleConfigStore(), TimeSpan.Zero));
    }

    [Fact]
    public void TheDefaultTtlIsFiveSeconds()
    {
        var options = new ModuleStoreCacheOptions();

        Assert.True(options.Enabled);
        Assert.Equal(TimeSpan.FromSeconds(5), options.Ttl);
    }

    [Fact]
    public void Registration_WrapsTheRegisteredStoresOnceAndHostPersistenceStillSeesTheInMemoryOnes()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IModuleEnablementStore, InMemoryModuleEnablementStore>();
        services.AddSingleton<IModuleConfigStore, InMemoryModuleConfigStore>();

        services.AddLariModuleStoreCaching();
        services.AddLariModuleStoreCaching(options => options.Enabled = false); // the second call changes nothing

        using var provider = services.BuildServiceProvider();
        var enablement = provider.GetRequiredService<IModuleEnablementStore>();
        Assert.IsType<CachingModuleEnablementStore>(enablement);
        Assert.IsType<CachingModuleConfigStore>(provider.GetRequiredService<IModuleConfigStore>());
        Assert.Same(enablement, provider.GetRequiredService<IModuleEnablementStore>());
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IModuleEnablementStore));
        var coverage = HostPersistence.DescribeCoverage(provider);
        Assert.Contains("Module enablement and configuration", coverage.InMemory);
    }

    [Fact]
    public void Registration_UsesTheFactoryOrInstanceOfTheOriginalRegistration()
    {
        var instance = new InMemoryModuleConfigStore();
        var services = new ServiceCollection();
        services.AddSingleton<IModuleEnablementStore>(_ => new InMemoryModuleEnablementStore());
        services.AddSingleton<IModuleConfigStore>(instance);

        services.AddLariModuleStoreCaching(options => options.Ttl = TimeSpan.FromSeconds(2));

        using var provider = services.BuildServiceProvider();
        Assert.IsType<CachingModuleEnablementStore>(provider.GetRequiredService<IModuleEnablementStore>());
        Assert.IsType<CachingModuleConfigStore>(provider.GetRequiredService<IModuleConfigStore>());
    }

    [Theory]
    [InlineData(false, 5)]
    [InlineData(true, 0)]
    public void Registration_DisabledOrZeroTtlLeavesTheStoresUncached(bool enabled, int ttlSeconds)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IModuleEnablementStore, InMemoryModuleEnablementStore>();
        services.AddSingleton<IModuleConfigStore, InMemoryModuleConfigStore>();

        services.AddLariModuleStoreCaching(options =>
        {
            options.Enabled = enabled;
            options.Ttl = TimeSpan.FromSeconds(ttlSeconds);
        });

        using var provider = services.BuildServiceProvider();
        Assert.IsType<InMemoryModuleEnablementStore>(provider.GetRequiredService<IModuleEnablementStore>());
        Assert.IsType<InMemoryModuleConfigStore>(provider.GetRequiredService<IModuleConfigStore>());
    }

    [Fact]
    public void Registration_WithoutAStoreRegisteredDoesNothing()
    {
        var services = new ServiceCollection();

        services.AddLariModuleStoreCaching();

        using var provider = services.BuildServiceProvider();
        Assert.Null(provider.GetService<IModuleEnablementStore>());
    }

    [Fact]
    public void Registration_ANegativeTtlIsRejected()
        => Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ServiceCollection().AddLariModuleStoreCaching(options => options.Ttl = TimeSpan.FromSeconds(-1)));

    // ---- generation validated on read (security review L5) ----

    [Fact]
    public async Task AnEntryOfAnOlderGenerationIsNeverServedAndTheInvalidationCoversEverySpellingOfTheTenant()
    {
        var cache = new ModuleStoreCache<string, int>(Ttl, new Clock());
        var loads = 0;
        ValueTask<int> Load() => ValueTask.FromResult(++loads);

        Assert.Equal(1, await cache.GetOrLoadAsync("tenant-a", "k", Load));
        Assert.Equal(1, await cache.GetOrLoadAsync("tenant-a", "k", Load));

        cache.Invalidate("  TENANT-A ");

        Assert.Equal(2, await cache.GetOrLoadAsync("tenant-a", "k", Load));
    }

    [Fact]
    public async Task ALoadThatStartedBeforeAnInvalidationIsNotServedLaterEvenIfItFinishesAfterIt()
    {
        var cache = new ModuleStoreCache<string, string>(Ttl, new Clock());

        var stale = await cache.GetOrLoadAsync("t", "k", () =>
        {
            cache.Invalidate("t");
            return ValueTask.FromResult("old");
        });
        var fresh = await cache.GetOrLoadAsync("t", "k", () => ValueTask.FromResult("new"));

        Assert.Equal("old", stale);
        Assert.Equal("new", fresh);
    }

    [Fact]
    public async Task WhenTheCacheIsFullTheEntriesOfInvalidatedTenantsAreDroppedFirst()
    {
        var cache = new ModuleStoreCache<string, int>(Ttl, new Clock());
        for (var index = 0; index < 20_000; index++)
        {
            await cache.GetOrLoadAsync("old-tenant", "k" + index, () => ValueTask.FromResult(index));
        }

        cache.Invalidate("old-tenant");
        await cache.GetOrLoadAsync("live-tenant", "k", () => ValueTask.FromResult(1));

        Assert.Equal(1, cache.Count);
    }
}

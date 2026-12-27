using System.Diagnostics.Metrics;
using Lari.AI.Core.Identity.Caching;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Runtime.Identity.Caching;
using Lari.AI.Runtime.Modules.Application;
using Lari.AI.Runtime.Tests.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Runtime.Tests.Identity.Caching;

/// <summary>The composition of the access cache: what is registered in each mode, how the stores are wrapped and how the settings are read.</summary>
public sealed class AccessCacheWiringTests
{
    private static ServiceCollection HostWithStores()
    {
        var services = new ServiceCollection();
        services.AddLariInMemoryCorePersistenceStores();
        services.AddLariAccessProfiles();
        return services;
    }

    [Fact]
    public void OffRegistersNothing()
    {
        var services = HostWithStores();
        var before = services.Count;

        services.AddLariAccessCache(new AccessCacheOptions(), AccessCacheMode.Off);

        Assert.Equal(before, services.Count);
        using var provider = services.BuildServiceProvider();
        Assert.IsType<Lari.AI.Runtime.Identity.Application.NoOpAccessInvalidator>(provider.GetRequiredService<IAccessInvalidator>());
    }

    [Fact]
    public async Task ProcessModeReplacesTheResolverAndTheInvalidatorAndWrapsTheThreeStores()
    {
        var services = HostWithStores();

        services.AddLariAccessCache(new AccessCacheOptions(), AccessCacheMode.Process);
        services.AddLariAccessCache(new AccessCacheOptions(), AccessCacheMode.Process); // idempotent
        await using var provider = services.BuildServiceProvider();

        Assert.IsType<CachingEffectiveAccessResolver>(provider.GetRequiredService<IEffectiveAccessResolver>());
        Assert.IsType<CachingAccessInvalidator>(provider.GetRequiredService<IAccessInvalidator>());
        Assert.IsType<InvalidatingTenantMembershipStore>(provider.GetRequiredService<ITenantMembershipStore>());
        Assert.IsType<InvalidatingUserAccessStore>(provider.GetRequiredService<IUserAccessStore>());
        Assert.IsType<InvalidatingAccessProfileStore>(provider.GetRequiredService<IAccessProfileStore>());
        Assert.NotNull(provider.GetService<IAccessChangeNotifier>());
        Assert.Single(services, d => d.ServiceType == typeof(IEffectiveAccessResolver));
    }

    [Fact]
    public async Task TheStoreTypeIsReportedThroughTheDecorators()
    {
        var services = HostWithStores();
        services.AddLariAccessCache(new AccessCacheOptions(), AccessCacheMode.Process);
        await using var provider = services.BuildServiceProvider();

        var type = HostPersistence.StoreTypeOf(provider.GetRequiredService<IUserAccessStore>());

        Assert.Equal("InMemoryUserAccessStore", type!.Name);
        Assert.False(HostPersistence.Describe(type).IsDurable);
    }

    [Fact]
    public async Task AWriteThroughTheRegisteredStoreInvalidatesTheRegisteredResolver()
    {
        var services = HostWithStores();
        services.AddLariAccessCache(new AccessCacheOptions(), AccessCacheMode.Process);
        await using var provider = services.BuildServiceProvider();
        var memberships = provider.GetRequiredService<ITenantMembershipStore>();
        var users = provider.GetRequiredService<IUserAccessStore>();
        var now = DateTimeOffset.UtcNow;
        await users.UpsertAsync(
            new Lari.AI.Core.Identity.Domain.UserAccessAccount(
                new Lari.AI.Core.Identity.Domain.UserAccessProfile("u1", "t", "u1@x", "U", [], [], true, now, now), "h", "s", 1),
            TestContext.Current.CancellationToken);
        await memberships.UpsertAsync(
            new Lari.AI.Core.Identity.Domain.TenantMembership("u1", "t", [], [], true, now, now) { ProfileIds = ["operator"] },
            TestContext.Current.CancellationToken);
        var resolver = provider.GetRequiredService<IEffectiveAccessResolver>();
        Assert.Contains("Operator", (await resolver.ResolveAsync("t", "u1", TestContext.Current.CancellationToken))!.Roles);

        await memberships.UpsertAsync(
            new Lari.AI.Core.Identity.Domain.TenantMembership("u1", "t", [], [], true, now, now) { ProfileIds = ["viewer"] },
            TestContext.Current.CancellationToken);

        var after = await resolver.ResolveAsync("t", "u1", TestContext.Current.CancellationToken);
        Assert.DoesNotContain("Operator", after!.Roles);
        Assert.Contains("Viewer", after.Roles);
    }

    [Fact]
    public void RedisModeReadsThePreviousKeysFromConfigurationUnlessTheyAreGiven()
    {
        const string oldSecret = "the-retired-secret-of-at-least-32-characters";
        const string newSecret = "the-current-secret-of-at-least-32-characters";
        var access = new EffectiveAccess("u1", "t1", "u1@x", "U One", "u1", [], [], [], ["runs.execute"]);
        var sealedUnderOld = new AccessCacheValueCodec(AccessCacheValueCodec.DeriveKey(oldSecret)).Seal("t1", "u1", 1, access);

        foreach (var fromConfiguration in new[] { true, false })
        {
            var services = HostWithStores();
            services.AddSingleton<IAccessCacheBackend, ProcessAccessCacheBackend>();
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
                .AddInMemoryCollection([new("LARI_ENCRYPTION_PREVIOUS_KEYS", $" {oldSecret} , ")]).Build());
            if (fromConfiguration)
            {
                services.AddLariAccessCache(new AccessCacheOptions(), AccessCacheMode.Redis, newSecret);
            }
            else
            {
                services.AddLariAccessCache(new AccessCacheOptions(), AccessCacheMode.Redis, newSecret, [oldSecret]);
            }

            using var provider = services.BuildServiceProvider();
            Assert.NotNull(provider.GetRequiredService<AccessCacheCoordinator>().Codec.TryOpen("t1", "u1", 1, sealedUnderOld, out _));
        }
    }

    [Fact]
    public void RedisModeNeedsABackendAndASecret()
    {
        var withoutBackend = HostWithStores();
        Assert.Throws<InvalidOperationException>(() => withoutBackend.AddLariAccessCache(new AccessCacheOptions(), AccessCacheMode.Redis, "a-secret-of-at-least-32-characters-long"));

        var withBackend = HostWithStores();
        withBackend.AddSingleton<IAccessCacheBackend, ProcessAccessCacheBackend>();
        withBackend.AddLariAccessCache(new AccessCacheOptions(), AccessCacheMode.Redis);
        using var provider = withBackend.BuildServiceProvider();
        var failure = Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<AccessCacheCoordinator>().Codec);
        Assert.Contains("LARI_ENCRYPTION_KEY", failure.Message);
    }

    [Fact]
    public void TheSettingsAreReadFromConfigurationAndValidated()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Lari:Access:Cache:Mode"] = "Process",
            ["Lari:Access:Cache:L1TtlSeconds"] = "9",
            ["Lari:Access:Cache:Strict"] = "true"
        }).Build();

        var options = configuration.GetLariAccessCacheOptions();

        Assert.Equal(AccessCacheMode.Process, options.Mode);
        Assert.Equal(9, options.L1TtlSeconds);
        Assert.True(options.Strict);
        Assert.Equal(30, options.L2TtlSeconds);

        var wrong = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Lari:Access:Cache:Mode"] = "memcached"
        }).Build();
        Assert.Contains("Allowed values", Assert.Throws<InvalidOperationException>(() => wrong.GetLariAccessCacheOptions()).Message);
        Assert.Equal(AccessCacheMode.Auto, new ConfigurationBuilder().Build().GetLariAccessCacheOptions().Mode);
    }

}

/// <summary>The meters of the access cache. The meter is process-wide, so this class runs while no other test does.</summary>
[Collection(ProcessWideStateCollection.Name)]
public sealed class AccessCacheMetricsTests
{
    private const string Tenant = "tenant-1";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task HitsMissesInvalidationsFallbacksAndTamperAreCounted()
    {
        var counts = new Dictionary<string, long>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == LariDiagnostics.ServiceName && instrument.Name.StartsWith("lari.access.cache.", StringComparison.Ordinal))
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            var key = instrument.Name + string.Concat(tags.ToArray().Select(tag => $"{{{tag.Key}={tag.Value}}}"));
            lock (counts)
            {
                counts[key] = counts.GetValueOrDefault(key) + value;
            }
        });
        listener.Start();

        var db = new AccessFixture();
        await db.SeedAsync(Tenant, "u1", ["viewer"], cancellationToken: Ct);
        var server = new FakeSharedLayer();
        var backend = server.Connect();
        var replica = new Replica(db, backend, AccessCacheMode.Redis, new ManualClock());

        await replica.Resolver.ResolveAsync(Tenant, "u1", Ct);       // l1 miss, l2 miss, store hit
        await replica.Resolver.ResolveAsync(Tenant, "u1", Ct);       // l1 hit
        await replica.RevokeAsync(Tenant, "u1", Ct);                 // two invalidations (membership)
        backend.Failure = new InvalidOperationException("down");
        await replica.Resolver.ResolveAsync(Tenant, "u1", Ct);       // l1 miss, backend fails: fallback{get}

        lock (counts)
        {
            Assert.Equal(1, counts.GetValueOrDefault("lari.access.cache.requests{layer=l1}{outcome=hit}"));
            Assert.True(counts.GetValueOrDefault("lari.access.cache.requests{layer=l1}{outcome=miss}") >= 2);
            Assert.Equal(1, counts.GetValueOrDefault("lari.access.cache.requests{layer=l2}{outcome=miss}"));
            Assert.True(counts.GetValueOrDefault("lari.access.cache.requests{layer=store}{outcome=hit}") >= 2);
            Assert.Equal(2, counts.GetValueOrDefault("lari.access.cache.invalidations{reason=membership}"));
            Assert.Equal(1, counts.GetValueOrDefault("lari.access.cache.fallback{operation=get}"));
        }

        // A forged value is counted as tamper and the stores answer.
        backend.Failure = null;
        replica.Clock.Advance(TimeSpan.FromSeconds(11));
        await replica.Resolver.ResolveAsync(Tenant, "u1", Ct);
        replica.Clock.Advance(TimeSpan.FromSeconds(11));
        var key = FakeSharedLayer.Key(Tenant, "u1");
        server.Values[key] = $"v1.{server.Epoch(Tenant)}.AAAA.AAAA";
        await replica.RevokeAsync(Tenant, "u1", Ct);
        server.Values[key] = $"v1.{server.Epoch(Tenant)}.AAAA.AAAA";
        await replica.Resolver.ResolveAsync(Tenant, "u1", Ct);
        lock (counts)
        {
            Assert.Equal(1, counts.GetValueOrDefault("lari.access.cache.tamper"));
        }
    }
}

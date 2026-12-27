using System.Security.Cryptography;
using Lari.AI.Core.UserMedia.Domain;
using Lari.AI.Core.UserMedia.Ports;
using Lari.AI.Storage.Application;
using Lari.AI.Storage.Configuration;
using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Infrastructure;
using Lari.AI.Storage.Ports;
using Lari.AI.Storage.Tests.Support;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Lari.AI.Storage.Tests.UserMedia;

public sealed class UserMediaStoreBehaviorTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static (ObjectStorageUserMediaStore Store, ForwardOnlyObjectStorage Storage, ManualTimeProvider Clock, InMemoryUserMediaRecordStore Records) Create(
        UserMediaOptions? options = null, bool tokens = true)
    {
        var clock = new ManualTimeProvider(Start);
        var storage = new ForwardOnlyObjectStorage(new InMemoryObjectStorage("storage-inmemory"));
        var resolver = new FixedStorageUsageResolver(storage);
        var records = new InMemoryUserMediaRecordStore();
        var store = new ObjectStorageUserMediaStore(
            resolver, records, options ?? new UserMediaOptions(),
            tokens ? new HmacUserMediaTokenProtector(RandomNumberGenerator.GetBytes(32)) : null, clock);
        return (store, storage, clock, records);
    }

    private static Task<UserMediaRecord> PutAsync(ObjectStorageUserMediaStore store)
        => store.PutAsync("t1", "alice", new UserMediaPutRequest("image/png", 4, "chat-upload"), new MemoryStream([1, 2, 3, 4]), Ct);

    [Fact]
    public async Task ListByCorrelation_ReturnsTheOwnersItemsOfThatCorrelation_WithExpiryApplied()
    {
        var (store, _, clock, _) = Create();
        var mine = await store.PutAsync("t1", "alice", new UserMediaPutRequest("image/png", 4, "chat-upload", CorrelationId: "job-1"), new MemoryStream([1, 2, 3, 4]), Ct);
        await PutAsync(store);
        await store.PutAsync("t1", "bob", new UserMediaPutRequest("image/png", 4, "chat-upload", CorrelationId: "job-1"), new MemoryStream([1, 2, 3, 4]), Ct);

        var found = await store.ListByCorrelationAsync("t1", "alice", "job-1", Ct);
        Assert.Equal(mine.MediaId, Assert.Single(found).MediaId);

        clock.Advance(TimeSpan.FromDays(400));
        Assert.Equal(UserMediaState.Expired, Assert.Single(await store.ListByCorrelationAsync("t1", "alice", "job-1", Ct)).State);
        await Assert.ThrowsAsync<ArgumentException>(() => store.ListByCorrelationAsync("t1", "alice", " ", Ct));
    }

    [Fact]
    public async Task DeleteAllForUser_RemovesEveryLiveItemOfThatOwnerOnly()
    {
        var (store, storage, _, _) = Create();
        var first = await PutAsync(store);
        var second = await PutAsync(store);
        var other = await store.PutAsync("t1", "bob", new UserMediaPutRequest("image/png", 4, "chat-upload"), new MemoryStream([1, 2, 3, 4]), Ct);

        var deleted = await store.DeleteAllForUserAsync("t1", "alice", Ct);

        Assert.Equal(2, deleted);
        Assert.All(await store.ListAsync("t1", "alice", Ct), record => Assert.Equal(UserMediaState.Deleted, record.State));
        Assert.False(await storage.ExistsAsync(first.StorageKey, Ct));
        Assert.False(await storage.ExistsAsync(second.StorageKey, Ct));
        Assert.Equal(UserMediaState.Available, (await store.GetRecordAsync("t1", "bob", other.MediaId, Ct))!.State);
        Assert.Equal(0, await store.DeleteAllForUserAsync("t1", "alice", Ct));
    }

    [Fact]
    public async Task ParallelUploadsAtTheLimitLetExactlyTheRemainingOnesThrough()
    {
        var (store, _, _, _) = Create(new UserMediaOptions { MaxItemsPerUser = 3 });
        await PutAsync(store);
        await PutAsync(store);

        var attempts = Enumerable.Range(0, 8).Select(async _ =>
        {
            try
            {
                await store.PutAsync("t1", "alice", new UserMediaPutRequest("image/png", 4, "chat-upload"), new SlowStream([1, 2, 3, 4]), Ct);
                return true;
            }
            catch (UserMediaQuotaExceededException)
            {
                return false;
            }
        }).ToArray();

        var results = await Task.WhenAll(attempts);

        Assert.Equal(1, results.Count(passed => passed));
        Assert.Equal(3, (await store.ListAsync("t1", "alice", Ct)).Count);
    }

    [Fact]
    public async Task TwoStoresOverOneIndexTogetherNeverPassTheLimit_AndARefusedUploadLeavesNoObject()
    {
        var clock = new ManualTimeProvider(Start);
        var storage = new InMemoryObjectStorage("storage-inmemory");
        var records = new InMemoryUserMediaRecordStore();
        var options = new UserMediaOptions { MaxItemsPerUser = 3 };
        var replicas = new[]
        {
            new ObjectStorageUserMediaStore(new FixedStorageUsageResolver(storage), records, options, null, clock),
            new ObjectStorageUserMediaStore(new FixedStorageUsageResolver(storage), records, options, null, clock)
        };

        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(async index =>
        {
            try
            {
                await replicas[index % 2].PutAsync("t1", "alice", new UserMediaPutRequest("image/png", 4, "chat-upload"), new SlowStream([1, 2, 3, 4]), Ct);
                return true;
            }
            catch (UserMediaQuotaExceededException)
            {
                return false;
            }
        }));

        // An in-process reservation can refuse an upload early, so fewer than three may pass; what must hold is that never more do
        // and that every refused upload left nothing behind.
        var passed = results.Count(result => result);
        Assert.InRange(passed, 1, 3);
        Assert.Equal(passed, (await records.ListByOwnerAsync("t1", "alice", Ct)).Count);
        Assert.Equal(passed, (await storage.ListAsync("user-media/", Ct)).Count);
    }

    [Fact]
    public async Task AnUploadThatPassedTheEarlyCheckIsRefusedWhenAnotherReplicaTookTheRoomBeforeItsInsert()
    {
        var clock = new ManualTimeProvider(Start);
        var storage = new InMemoryObjectStorage("storage-inmemory");
        var inner = new InMemoryUserMediaRecordStore();
        var records = new DeleteAfterListStore(inner);
        var store = new ObjectStorageUserMediaStore(new FixedStorageUsageResolver(storage), records, new UserMediaOptions { MaxItemsPerUser = 1 }, null, clock);
        records.BeforeQuotaInsert = () => inner.InsertAsync(
            new UserMediaRecord("other-replica", "t1", "alice", "k", "image/png", 4, new string('a', 64), "chat-upload", Start, Start.AddDays(7), UserMediaState.Available, null, null)).AsTask();

        var error = await Assert.ThrowsAsync<UserMediaQuotaExceededException>(() => PutAsync(store));

        Assert.Equal("items", error.Limit);
        Assert.Empty(await storage.ListAsync("user-media/", Ct));
        Assert.Single(await inner.ListByOwnerAsync("t1", "alice", Ct));
    }

    [Fact]
    public async Task AReleasedReservationLetsALaterUploadThroughAfterAFailedOne()
    {
        var (store, _, _, _) = Create(new UserMediaOptions { MaxItemsPerUser = 1 });

        await Assert.ThrowsAsync<InvalidDataException>(() => store.PutAsync(
            "t1", "alice", new UserMediaPutRequest("image/png", 8, "chat-upload"), new MemoryStream([1, 2, 3]), Ct));
        var record = await PutAsync(store);

        Assert.Equal(UserMediaState.Available, record.State);
    }

    [Fact]
    public async Task ASweepThatReadAnItemBeforeItWasDeletedLeavesItDeleted()
    {
        var clock = new ManualTimeProvider(Start);
        var storage = new InMemoryObjectStorage("storage-inmemory");
        var inner = new InMemoryUserMediaRecordStore();
        var records = new DeleteAfterListStore(inner);
        var store = new ObjectStorageUserMediaStore(new FixedStorageUsageResolver(storage), records, new UserMediaOptions(), null, clock);
        var record = await PutAsync(store);
        clock.Advance(TimeSpan.FromDays(30));
        records.OnListed = async () => Assert.True(await store.DeleteAsync("t1", "alice", record.MediaId, Ct));

        var result = await store.ExpireDueAsync(clock.GetUtcNow(), 10, Ct);

        Assert.Equal(0, result.Expired);
        Assert.Equal(UserMediaState.Deleted, (await inner.GetAsync("t1", "alice", record.MediaId, Ct))!.State);
    }

    private sealed class SlowStream(byte[] data) : MemoryStream(data)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(50, cancellationToken);
            return await base.ReadAsync(buffer, cancellationToken);
        }
    }

    private sealed class DeleteAfterListStore(InMemoryUserMediaRecordStore inner) : IUserMediaRecordStore
    {
        public Func<Task>? OnListed { get; set; }

        public Func<Task>? BeforeQuotaInsert { get; set; }

        public async ValueTask<IReadOnlyList<UserMediaRecord>> ListDueAsync(DateTimeOffset now, int limit, UserMediaDueCursor? after = null, CancellationToken cancellationToken = default)
        {
            var page = await inner.ListDueAsync(now, limit, after, cancellationToken);
            if (OnListed is { } hook)
            {
                OnListed = null;
                await hook();
            }

            return page;
        }

        public ValueTask InsertAsync(UserMediaRecord record, CancellationToken cancellationToken = default) => inner.InsertAsync(record, cancellationToken);

        public async ValueTask<UserMediaQuotaInsert> InsertWithinQuotaAsync(UserMediaRecord record, int maxItems, long maxBytes, DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            if (BeforeQuotaInsert is { } hook)
            {
                BeforeQuotaInsert = null;
                await hook();
            }

            return await inner.InsertWithinQuotaAsync(record, maxItems, maxBytes, now, cancellationToken);
        }

        public ValueTask<UserMediaRecord?> GetAsync(string tenantId, string ownerUserId, string mediaId, CancellationToken cancellationToken = default) => inner.GetAsync(tenantId, ownerUserId, mediaId, cancellationToken);

        public ValueTask<bool> ReplaceAsync(UserMediaRecord record, CancellationToken cancellationToken = default) => inner.ReplaceAsync(record, cancellationToken);

        public ValueTask<bool> ReplaceIfStateAsync(UserMediaRecord record, UserMediaState expected, CancellationToken cancellationToken = default) => inner.ReplaceIfStateAsync(record, expected, cancellationToken);

        public ValueTask<bool> RemoveAsync(string tenantId, string ownerUserId, string mediaId, CancellationToken cancellationToken = default) => inner.RemoveAsync(tenantId, ownerUserId, mediaId, cancellationToken);

        public ValueTask<IReadOnlyList<UserMediaRecord>> ListByOwnerAsync(string tenantId, string ownerUserId, CancellationToken cancellationToken = default) => inner.ListByOwnerAsync(tenantId, ownerUserId, cancellationToken);

        public ValueTask<UserMediaUsage> GetUsageAsync(string tenantId, string ownerUserId, DateTimeOffset now, CancellationToken cancellationToken = default) => inner.GetUsageAsync(tenantId, ownerUserId, now, cancellationToken);

        public ValueTask<IReadOnlyList<UserMediaRecord>> ListTombstonesAsync(DateTimeOffset olderThan, int limit, CancellationToken cancellationToken = default) => inner.ListTombstonesAsync(olderThan, limit, cancellationToken);

        public ValueTask<bool> TryAcquireLeaseAsync(string name, string holder, DateTimeOffset now, TimeSpan duration, CancellationToken cancellationToken = default) => inner.TryAcquireLeaseAsync(name, holder, now, duration, cancellationToken);

        public ValueTask ReleaseLeaseAsync(string name, string holder, CancellationToken cancellationToken = default) => inner.ReleaseLeaseAsync(name, holder, cancellationToken);
    }

    [Fact]
    public async Task OpenRead_AsksTheProviderForTheRangeInsteadOfReadingFromTheStart()
    {
        var (store, storage, _, _) = Create();
        var record = await PutAsync(store);

        var result = await store.OpenReadAsync("t1", "alice", record.MediaId, new UserMediaByteRange(1, 2), Ct);

        Assert.Equal(UserMediaReadStatus.Ok, result.Status);
        await using var content = result.Content!;
        using var copy = new MemoryStream();
        await content.CopyToAsync(copy, Ct);
        Assert.Equal([2, 3], copy.ToArray());
        Assert.Equal([(1L, (long?)2L)], storage.RangeCalls);
    }

    [Fact]
    public async Task ContentReader_GivesTheBytesToTheOwnerOnly_UpToTheLimit_WhileTheyLive()
    {
        var (store, _, clock, _) = Create();
        var record = await PutAsync(store);
        var services = new ServiceCollection().AddSingleton<IUserMediaStore>(store);
        services.AddLariUserMedia(Config());
        var reader = services.BuildServiceProvider().GetRequiredService<IUserMediaContentReader>();

        var own = await reader.ReadAsync("t1", "alice", record.MediaId, 4, Ct);
        Assert.Equal(UserMediaContentStatus.Ok, own.Status);
        Assert.Equal([1, 2, 3, 4], own.Data.ToArray());
        Assert.Equal("image/png", own.ContentType);
        Assert.Equal(UserMediaContentStatus.TooLarge, (await reader.ReadAsync("t1", "alice", record.MediaId, 3, Ct)).Status);
        Assert.Equal(UserMediaContentStatus.Unavailable, (await reader.ReadAsync("t1", "bob", record.MediaId, 4, Ct)).Status);
        Assert.Equal(UserMediaContentStatus.Unavailable, (await reader.ReadAsync("t2", "alice", record.MediaId, 4, Ct)).Status);

        clock.Advance(TimeSpan.FromDays(100));
        Assert.Equal(UserMediaContentStatus.Unavailable, (await reader.ReadAsync("t1", "alice", record.MediaId, 4, Ct)).Status);
    }

    [Fact]
    public async Task Access_UsesTheProviderSignedUrl_WhenItCanSign()
    {
        var (store, storage, _, _) = Create();
        storage.PublicUrl = "https://signed.example/object?sig=1";
        var record = await PutAsync(store);

        var grant = await store.CreateAccessAsync("t1", "alice", record.MediaId, UserMediaDisposition.Inline, TimeSpan.FromMinutes(5), Ct);

        Assert.Equal(UserMediaAccessMode.SignedUrl, grant!.Mode);
        Assert.Equal("https://signed.example/object?sig=1", grant.Url);
        Assert.Null(grant.Token);
        Assert.Equal(1, storage.PublicUrlCalls);
    }

    [Fact]
    public async Task Access_UsesHostTokenForAttachment_SoDownloadDispositionIsHonored()
    {
        var (store, storage, _, _) = Create();
        storage.PublicUrl = "https://signed.example/object?sig=1";
        var record = await PutAsync(store);

        var grant = await store.CreateAccessAsync("t1", "alice", record.MediaId, UserMediaDisposition.Attachment, TimeSpan.FromMinutes(5), Ct);

        Assert.Equal(UserMediaAccessMode.HostToken, grant!.Mode);
        Assert.Null(grant.Url);
        Assert.False(string.IsNullOrEmpty(grant.Token));
        Assert.Equal(0, storage.PublicUrlCalls);
    }

    [Fact]
    public async Task Access_IsNeverASignedUrl_ForSomeoneElsesMedia_OrWhenTheModeIsHost()
    {
        var (store, storage, _, _) = Create();
        storage.PublicUrl = "https://signed.example/x";
        var record = await PutAsync(store);

        Assert.Null(await store.CreateAccessAsync("t1", "bob", record.MediaId, UserMediaDisposition.Inline, TimeSpan.FromMinutes(5), Ct));
        Assert.Equal(0, storage.PublicUrlCalls);

        var (hostStore, hostStorage, _, _) = Create(new UserMediaOptions { AccessMode = UserMediaAccessPreference.Host });
        hostStorage.PublicUrl = "https://signed.example/x";
        var hostRecord = await PutAsync(hostStore);
        var grant = await hostStore.CreateAccessAsync("t1", "alice", hostRecord.MediaId, UserMediaDisposition.Inline, TimeSpan.FromMinutes(5), Ct);
        Assert.Equal(UserMediaAccessMode.HostToken, grant!.Mode);
        Assert.Equal(0, hostStorage.PublicUrlCalls);
    }

    [Fact]
    public async Task Access_WithoutASignedUrlOrAProtector_FailsClearly()
    {
        var (store, _, _, _) = Create(tokens: false);
        var record = await PutAsync(store);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.CreateAccessAsync("t1", "alice", record.MediaId, UserMediaDisposition.Inline, TimeSpan.FromMinutes(5), Ct));
    }

    [Fact]
    public async Task Access_NeverOutlivesTheMedia()
    {
        var (store, _, clock, _) = Create();
        var record = await PutAsync(store);
        clock.Advance(TimeSpan.FromDays(7) - TimeSpan.FromMinutes(2));

        var grant = await store.CreateAccessAsync("t1", "alice", record.MediaId, UserMediaDisposition.Inline, TimeSpan.FromMinutes(30), Ct);

        Assert.Equal(record.ExpiresAt, grant!.ExpiresAt);
    }

    [Fact]
    public async Task Put_RefusesBadRequests()
    {
        var (store, _, _, _) = Create();
        var content = new MemoryStream([1]);

        await Assert.ThrowsAsync<ArgumentException>(() => store.PutAsync("t1", "alice", new UserMediaPutRequest("png", 1, "s"), content, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.PutAsync("t1", "alice", new UserMediaPutRequest("image/png", 0, "s"), content, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.PutAsync("t1", "alice", new UserMediaPutRequest("image/png", 1, " "), content, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.PutAsync("t1", " ", new UserMediaPutRequest("image/png", 1, "s"), content, Ct));
    }

    [Fact]
    public async Task Sweeper_OnlyExpiresWhatIsDue_AcrossTenants()
    {
        var (store, storage, clock, records) = Create();
        var a = await PutAsync(store);
        clock.Advance(TimeSpan.FromDays(6));
        var b = await store.PutAsync("t2", "alice", new UserMediaPutRequest("image/png", 4, "s"), new MemoryStream([9, 9, 9, 9]), Ct);
        clock.Advance(TimeSpan.FromDays(2));

        await store.ExpireDueAsync(clock.GetUtcNow(), 10, Ct);

        Assert.False(await storage.ExistsAsync(a.StorageKey, Ct));
        Assert.True(await storage.ExistsAsync(b.StorageKey, Ct));
        Assert.Equal(UserMediaState.Available, (await records.GetAsync("t2", "alice", b.MediaId, Ct))!.State);
    }

    [Fact]
    public async Task ExpiryService_TakesTheLease_SoOnlyOneReplicaSweeps()
    {
        var (store, storage, clock, records) = Create();
        var record = await PutAsync(store);
        clock.Advance(TimeSpan.FromDays(8));
        var options = new UserMediaOptions();
        var first = new UserMediaExpiryService(store, records, options, clock);
        var second = new UserMediaExpiryService(store, records, options, clock);

        Assert.True(await records.TryAcquireLeaseAsync(UserMediaExpiryService.LeaseName, "another-replica", clock.GetUtcNow(), TimeSpan.FromMinutes(5), Ct));
        Assert.Null(await first.RunPassAsync(Ct));
        Assert.True(await storage.ExistsAsync(record.StorageKey, Ct));

        clock.Advance(TimeSpan.FromMinutes(6));
        Assert.Equal(new UserMediaExpiryResult(1, 0, 0), await second.RunPassAsync(Ct));
        Assert.False(await storage.ExistsAsync(record.StorageKey, Ct));
        Assert.Equal(new UserMediaExpiryResult(0, 0, 0), await first.RunPassAsync(Ct));
    }

    [Fact]
    public void Key_HoldsOnlyHashes_AndIsStable()
    {
        var key = UserMediaKey.For("tenant/with?odd chars", "a@b.c", "abc");

        Assert.Equal(key, UserMediaKey.For("tenant/with?odd chars", "a@b.c", "abc"));
        Assert.Equal(4, key.Split('/').Length);
        Assert.NotEqual(key, UserMediaKey.For("tenant/with?odd chars", "a@b.d", "abc"));
        Assert.Matches("^[0-9a-f]{32}$", UserMediaKey.NewMediaId());
        Assert.NotEqual(UserMediaKey.NewMediaId(), UserMediaKey.NewMediaId());
        StorageKeyValidator.Validate(key);
    }

    [Fact]
    public void Descriptor_IsAConfigurableUsage()
    {
        var usage = StorageUsages.Find(StorageUsages.UserMedia);

        Assert.NotNull(usage);
        Assert.True(usage.Configurable);
        Assert.Equal("user-media", usage.Usage);
    }

    [Fact]
    public void Options_DefaultsAndValidation()
    {
        var defaults = UserMediaOptions.FromConfiguration(new ConfigurationBuilder().Build());
        Assert.Equal(7, defaults.RetentionDays);
        Assert.Equal(500L * 1024 * 1024, defaults.MaxBytesPerUser);
        Assert.Equal(50, defaults.MaxItemsPerUser);
        Assert.Equal(300, defaults.AccessTtlSeconds);
        Assert.Equal(UserMediaAccessPreference.Auto, defaults.AccessMode);

        var custom = UserMediaOptions.FromConfiguration(Config(("Lari:UserMedia:RetentionDays", "30"), ("Lari:UserMedia:AccessMode", "Host"), ("Lari:UserMedia:MaxItemsPerUser", "5")));
        Assert.Equal(30, custom.RetentionDays);
        Assert.Equal(UserMediaAccessPreference.Host, custom.AccessMode);
        Assert.Equal(5, custom.MaxItemsPerUser);

        foreach (var (key, value) in new[]
        {
            ("RetentionDays", "0"), ("RetentionDays", "31"), ("RetentionDays", "abc"), ("MaxBytesPerUser", "0"), ("MaxItemsPerUser", "-1"),
            ("AccessTtlSeconds", "5"), ("AccessTtlSeconds", "4000"), ("AccessMode", "cloud"), ("ExpiryIntervalMinutes", "0"), ("ExpiryBatchSize", "5000"),
        })
        {
            var error = Assert.Throws<InvalidOperationException>(() => UserMediaOptions.FromConfiguration(Config(($"Lari:UserMedia:{key}", value))));
            Assert.Contains($"Lari:UserMedia:{key}", error.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ATenantWithItsOwnRetention_KeepsItsMediaThatLong()
    {
        var options = UserMediaOptions.FromConfiguration(Config(("Lari:UserMedia:TenantRetentionDays:t1", "2")));
        var (store, _, _, _) = Create(options);

        var own = await PutAsync(store);
        var other = await store.PutAsync("t2", "alice", new UserMediaPutRequest("image/png", 4, "chat-upload"), new MemoryStream([1, 2, 3, 4]), Ct);

        Assert.Equal(Start.AddDays(2), own.ExpiresAt);
        Assert.Equal(Start.AddDays(7), other.ExpiresAt);
        var error = Assert.Throws<InvalidOperationException>(
            () => UserMediaOptions.FromConfiguration(Config(("Lari:UserMedia:TenantRetentionDays:t1", "31"))));
        Assert.Contains("Lari:UserMedia:TenantRetentionDays:t1", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Registration_ProvidesTheStore_TheSweeper_AndTheInMemoryIndex()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(Config(("Lari:UserMedia:RetentionDays", "3")));
        services.AddSingleton<Lari.AI.Core.Modules.Ports.IModuleRegistry>(new FakeModuleRegistry());
        services.AddSingleton<Lari.AI.Core.Modules.Ports.IModuleEnablementStore>(new FakeModuleEnablementStore());
        services.AddLariUserMedia(Config(("Lari:UserMedia:RetentionDays", "3")));
        services.AddLariUserMedia(Config());
        using var provider = services.BuildServiceProvider();

        Assert.IsType<ObjectStorageUserMediaStore>(provider.GetRequiredService<IUserMediaStore>());
        Assert.IsType<InMemoryUserMediaRecordStore>(provider.GetRequiredService<IUserMediaRecordStore>());
        Assert.Equal(3, provider.GetRequiredService<UserMediaOptions>().RetentionDays);
        Assert.Single(provider.GetServices<IHostedService>().OfType<UserMediaExpiryService>());
    }

    [Fact]
    public void Registration_StopsAtStartup_OnAnInvalidSetting()
    {
        var services = new ServiceCollection();

        Assert.Throws<InvalidOperationException>(() => services.AddLariUserMedia(Config(("Lari:UserMedia:RetentionDays", "99"))));
    }

    [Fact]
    public void TokenProtector_RejectsTamperedAndForeignTokens()
    {
        var protector = new HmacUserMediaTokenProtector(RandomNumberGenerator.GetBytes(32));
        var other = new HmacUserMediaTokenProtector(RandomNumberGenerator.GetBytes(32));
        var payload = new UserMediaTokenPayload("t1", "alice", "m1", UserMediaDisposition.Inline, Start);
        var token = protector.Protect(payload);

        Assert.Equal(payload, protector.Unprotect(token));
        Assert.Null(other.Unprotect(token));
        Assert.Null(protector.Unprotect(token + "A"));
        Assert.Null(protector.Unprotect("a." + token.Split('.')[1]));
        Assert.Null(protector.Unprotect("garbage"));
        Assert.Null(protector.Unprotect(""));
        Assert.Throws<ArgumentException>(() => new HmacUserMediaTokenProtector(new byte[4]));
    }

    private static IConfigurationRoot Config(params (string Key, string Value)[] values)
        => new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();
}

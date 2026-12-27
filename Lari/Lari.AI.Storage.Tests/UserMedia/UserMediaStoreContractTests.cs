using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Lari.AI.Core.UserMedia.Domain;
using Lari.AI.Storage.Application;
using Lari.AI.Storage.Configuration;
using Lari.AI.Storage.Infrastructure;
using Lari.AI.Storage.Ports;
using Lari.AI.Storage.Tests.Support;
using Xunit;

namespace Lari.AI.Storage.Tests.UserMedia;

/// <summary>
/// Behavior every provider must show under <see cref="ObjectStorageUserMediaStore"/>: owner-only access, expiry on read and by the
/// sweeper, quota, early delete, ranges, and keys that never carry the user's names. A provider test project derives from it with a
/// factory over its own storage (the in-memory double here, the local disk provider in its own project).
/// </summary>
public abstract partial class UserMediaStoreContractTests : IAsyncLifetime
{
    protected static readonly DateTimeOffset Start = new(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);

    protected ManualTimeProvider Clock { get; } = new(Start);

    protected InMemoryUserMediaRecordStore Records { get; } = new();

    protected IObjectStorage Storage { get; private set; } = null!;

    protected FixedStorageUsageResolver Resolver { get; private set; } = null!;

    protected ObjectStorageUserMediaStore Store { get; private set; } = null!;

    protected virtual UserMediaOptions Options => new() { MaxItemsPerUser = 3, MaxBytesPerUser = 1000 };

    protected abstract Task<IObjectStorage> CreateStorageAsync();

    protected virtual ValueTask DisposeStorageAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync()
    {
        Storage = await CreateStorageAsync();
        Resolver = new FixedStorageUsageResolver(Storage);
        Store = new ObjectStorageUserMediaStore(
            Resolver, Records, Options, new HmacUserMediaTokenProtector(RandomNumberGenerator.GetBytes(32)), Clock);
    }

    public ValueTask DisposeAsync() => DisposeStorageAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static MemoryStream Bytes(int size, byte seed = 1) => new(Enumerable.Range(0, size).Select(i => (byte)(seed + i)).ToArray());

    protected Task<UserMediaRecord> PutAsync(string tenant = "t1", string owner = "alice", int size = 100, string? correlationId = null, TimeSpan? retention = null)
        => Store.PutAsync(tenant, owner, new UserMediaPutRequest("image/png", size, "chat-upload", "s1", correlationId, retention), Bytes(size), Ct);

    [GeneratedRegex("^user-media/[0-9a-f]{32}/[0-9a-f]{32}/[0-9a-f]{32}$")]
    private static partial Regex KeyShape();

    [Fact]
    public async Task Put_StoresTheBytesUnderAnOwnerPrefixedRandomKey_ThatNeverHoldsTheNames()
    {
        var record = await PutAsync("tenant-x", "alice@example.com");

        Assert.Matches(KeyShape(), record.StorageKey);
        Assert.DoesNotContain("alice", record.StorageKey, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("tenant-x", record.StorageKey, StringComparison.Ordinal);
        Assert.EndsWith("/" + record.MediaId, record.StorageKey, StringComparison.Ordinal);
        Assert.Equal(UserMediaState.Available, record.State);
        Assert.Equal(Start, record.CreatedAt);
        Assert.Equal(Start.AddDays(7), record.ExpiresAt);
        Assert.Equal(100, record.SizeBytes);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Bytes(100).ToArray())).ToLowerInvariant(), record.Sha256);
        Assert.Equal(("user-media", "tenant-x"), Assert.Single(Resolver.Calls));
        Assert.True(await Storage.ExistsAsync(record.StorageKey, Ct));
        var second = await PutAsync("tenant-x", "alice@example.com");
        Assert.NotEqual(record.MediaId, second.MediaId);
    }

    [Fact]
    public async Task Owner_CanReadTheWholeContent()
    {
        var record = await PutAsync();

        await using var read = await Store.OpenReadAsync("t1", "alice", record.MediaId, null, Ct);

        Assert.Equal(UserMediaReadStatus.Ok, read.Status);
        Assert.False(read.IsPartial);
        Assert.Equal(100, read.TotalLength);
        Assert.Equal(Bytes(100).ToArray(), await ReadAllAsync(read.Content!));
    }

    [Fact]
    public async Task AnotherUser_AnotherTenant_OrAnUnknownId_AreAllNotFound_AndNothingChanges()
    {
        var record = await PutAsync();
        var unknown = new string('0', 32);

        foreach (var (tenant, owner, id) in new[] { ("t1", "bob", record.MediaId), ("t2", "alice", record.MediaId), ("t1", "alice", unknown), ("T1", "alice", record.MediaId) })
        {
            await using var read = await Store.OpenReadAsync(tenant, owner, id, null, Ct);
            Assert.Equal(UserMediaReadStatus.NotFound, read.Status);
            Assert.Null(read.Record);
            Assert.Null(await Store.GetRecordAsync(tenant, owner, id, Ct));
            Assert.Null(await Store.CreateAccessAsync(tenant, owner, id, UserMediaDisposition.Inline, TimeSpan.FromMinutes(5), Ct));
            Assert.False(await Store.DeleteAsync(tenant, owner, id, Ct));
        }

        Assert.Empty(await Store.ListAsync("t1", "bob", Ct));
        Assert.Empty(await Store.ListAsync("t2", "alice", Ct));
        Assert.Equal(UserMediaState.Available, (await Store.GetRecordAsync("t1", "alice", record.MediaId, Ct))!.State);
        Assert.True(await Storage.ExistsAsync(record.StorageKey, Ct));
    }

    [Fact]
    public async Task ReadAfterExpiry_Fails_BeforeTheSweeperRuns()
    {
        var record = await PutAsync();
        Clock.Advance(TimeSpan.FromDays(7) - TimeSpan.FromSeconds(1));
        await using (var still = await Store.OpenReadAsync("t1", "alice", record.MediaId, null, Ct))
        {
            Assert.Equal(UserMediaReadStatus.Ok, still.Status);
        }

        Clock.Advance(TimeSpan.FromSeconds(1));

        await using var read = await Store.OpenReadAsync("t1", "alice", record.MediaId, null, Ct);
        Assert.Equal(UserMediaReadStatus.Expired, read.Status);
        Assert.Null(read.Content);
        Assert.Equal(UserMediaState.Expired, (await Store.GetRecordAsync("t1", "alice", record.MediaId, Ct))!.State);
        Assert.Equal(UserMediaState.Expired, Assert.Single(await Store.ListAsync("t1", "alice", Ct)).State);
        Assert.Null(await Store.CreateAccessAsync("t1", "alice", record.MediaId, UserMediaDisposition.Inline, TimeSpan.FromMinutes(5), Ct));
        Assert.True(await Storage.ExistsAsync(record.StorageKey, Ct), "the sweeper has not run, so the object is still there");
    }

    [Fact]
    public async Task Sweeper_DeletesTheObject_MarksExpired_KeepsTheTombstone30Days_ThenRemovesIt()
    {
        var old = await PutAsync(correlationId: "job-1");
        Clock.Advance(TimeSpan.FromDays(3));
        var young = await PutAsync();
        Clock.Advance(TimeSpan.FromDays(4));

        var first = await Store.ExpireDueAsync(Clock.GetUtcNow(), 10, Ct);

        Assert.Equal(new UserMediaExpiryResult(1, 0, 0), first);
        Assert.False(await Storage.ExistsAsync(old.StorageKey, Ct));
        Assert.True(await Storage.ExistsAsync(young.StorageKey, Ct));
        var tombstone = await Records.GetAsync("t1", "alice", old.MediaId, Ct);
        Assert.Equal(UserMediaState.Expired, tombstone!.State);
        Assert.Equal("job-1", tombstone.CorrelationId);
        Assert.Equal(UserMediaState.Available, (await Records.GetAsync("t1", "alice", young.MediaId, Ct))!.State);

        Clock.Advance(TimeSpan.FromDays(29));
        Assert.Equal(new UserMediaExpiryResult(1, 0, 0), await Store.ExpireDueAsync(Clock.GetUtcNow(), 10, Ct));
        Assert.NotNull(await Records.GetAsync("t1", "alice", old.MediaId, Ct));

        Clock.Advance(TimeSpan.FromDays(2));
        var purge = await Store.ExpireDueAsync(Clock.GetUtcNow(), 10, Ct);
        Assert.Equal(1, purge.Purged);
        Assert.Null(await Records.GetAsync("t1", "alice", old.MediaId, Ct));
        Assert.NotNull(await Records.GetAsync("t1", "alice", young.MediaId, Ct));
    }

    [Fact]
    public async Task Sweeper_WalksTheWholeBacklog_InPages()
    {
        var keys = new List<string>();
        for (var index = 0; index < 3; index++)
        {
            keys.Add((await PutAsync(owner: "owner" + index)).StorageKey);
        }

        Clock.Advance(TimeSpan.FromDays(8));
        var result = await Store.ExpireDueAsync(Clock.GetUtcNow(), 1, Ct);

        Assert.Equal(new UserMediaExpiryResult(3, 0, 0), result);
        foreach (var key in keys)
        {
            Assert.False(await Storage.ExistsAsync(key, Ct));
        }
    }

    [Fact]
    public async Task Sweeper_ATenantWhoseProviderCannotBeResolved_IsCounted_AndDoesNotBlockOthers()
    {
        var bad = await PutAsync("bad-tenant");
        var good = await PutAsync("good-tenant");
        Clock.Advance(TimeSpan.FromDays(8));
        Resolver.FailingTenants.Add("bad-tenant");

        var result = await Store.ExpireDueAsync(Clock.GetUtcNow(), 1, Ct);

        Assert.Equal(new UserMediaExpiryResult(1, 1, 0), result);
        Assert.True(await Storage.ExistsAsync(bad.StorageKey, Ct));
        Assert.False(await Storage.ExistsAsync(good.StorageKey, Ct));

        Resolver.FailingTenants.Clear();
        Assert.Equal(new UserMediaExpiryResult(1, 0, 0), await Store.ExpireDueAsync(Clock.GetUtcNow(), 1, Ct));
    }

    [Fact]
    public async Task Quota_Items_RefusesBeforeStoringAnything_AndExpiredItemsFreeTheRoom()
    {
        await PutAsync(size: 10);
        await PutAsync(size: 10);
        await PutAsync(size: 10);
        var before = (await Storage.ListAsync("user-media/", Ct)).Count;

        var error = await Assert.ThrowsAsync<UserMediaQuotaExceededException>(() => PutAsync(size: 10));

        Assert.Equal("items", error.Limit);
        Assert.Equal(3, error.Max);
        Assert.Equal(before, (await Storage.ListAsync("user-media/", Ct)).Count);
        await PutAsync(owner: "bob", size: 10);

        Clock.Advance(TimeSpan.FromDays(8));
        await PutAsync(size: 10);
    }

    [Fact]
    public async Task Quota_Bytes_CountsTheActiveBytesOfTheOwner()
    {
        await PutAsync(size: 600);

        var error = await Assert.ThrowsAsync<UserMediaQuotaExceededException>(() => PutAsync(size: 401));

        Assert.Equal("bytes", error.Limit);
        Assert.Equal(600, error.Current);
        await PutAsync(size: 400);
    }

    [Fact]
    public async Task EarlyDelete_RemovesTheBytes_KeepsATombstone_AndIsOwnerOnly()
    {
        var record = await PutAsync();
        Clock.Advance(TimeSpan.FromDays(1));

        Assert.False(await Store.DeleteAsync("t1", "bob", record.MediaId, Ct));
        Assert.True(await Storage.ExistsAsync(record.StorageKey, Ct));
        Assert.True(await Store.DeleteAsync("t1", "alice", record.MediaId, Ct));

        Assert.False(await Storage.ExistsAsync(record.StorageKey, Ct));
        Assert.Equal(UserMediaState.Deleted, (await Store.GetRecordAsync("t1", "alice", record.MediaId, Ct))!.State);
        await using (var read = await Store.OpenReadAsync("t1", "alice", record.MediaId, null, Ct))
        {
            Assert.Equal(UserMediaReadStatus.Deleted, read.Status);
        }

        Assert.False(await Store.DeleteAsync("t1", "alice", record.MediaId, Ct));

        Clock.Advance(TimeSpan.FromDays(31));
        var purge = await Store.ExpireDueAsync(Clock.GetUtcNow(), 10, Ct);
        Assert.Equal(1, purge.Purged);
        Assert.Null(await Records.GetAsync("t1", "alice", record.MediaId, Ct));
    }

    [Theory]
    [InlineData(0, 9, 0, 10)]
    [InlineData(10, 19, 10, 10)]
    [InlineData(95, -1, 95, 5)]
    [InlineData(95, 5000, 95, 5)]
    [InlineData(-1, 7, 93, 7)]
    [InlineData(-1, 500, 0, 100)]
    public async Task Range_ServesExactlyTheRequestedBytes(long from, long to, long expectedStart, long expectedLength)
    {
        var record = await PutAsync();

        await using var read = await Store.OpenReadAsync("t1", "alice", record.MediaId, new UserMediaByteRange(from < 0 ? null : from, to < 0 ? null : to), Ct);

        Assert.Equal(UserMediaReadStatus.Ok, read.Status);
        Assert.Equal(expectedStart, read.RangeStart);
        Assert.Equal(expectedLength, read.RangeLength);
        Assert.Equal(100, read.TotalLength);
        Assert.Equal(expectedLength != 100, read.IsPartial);
        Assert.Equal(Bytes(100).ToArray().Skip((int)expectedStart).Take((int)expectedLength).ToArray(), await ReadAllAsync(read.Content!));
    }

    [Theory]
    [InlineData(100, -1)]
    [InlineData(200, 300)]
    [InlineData(50, 10)]
    [InlineData(-1, 0)]
    public async Task Range_ThatDoesNotFit_IsNotSatisfiable(long from, long to)
    {
        var record = await PutAsync();

        await using var read = await Store.OpenReadAsync("t1", "alice", record.MediaId, new UserMediaByteRange(from < 0 ? null : from, to < 0 ? null : to), Ct);

        Assert.Equal(UserMediaReadStatus.RangeNotSatisfiable, read.Status);
        Assert.Equal(100, read.TotalLength);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Put_WhoseStreamDoesNotMatchTheDeclaredSize_IsRefused_AndLeavesNothingBehind(bool longer)
    {
        var request = new UserMediaPutRequest("video/mp4", 100, "test");
        var content = Bytes(longer ? 150 : 60);

        await Assert.ThrowsAsync<InvalidDataException>(() => Store.PutAsync("t1", "alice", request, content, Ct));

        Assert.Empty(await Storage.ListAsync("user-media/", Ct));
        Assert.Empty(await Store.ListAsync("t1", "alice", Ct));
    }

    [Fact]
    public async Task Retention_OfAnItem_IsClampedToTheAllowedRange()
    {
        var tooShort = await PutAsync(retention: TimeSpan.FromHours(1));
        var tooLong = await PutAsync(retention: TimeSpan.FromDays(90));
        var custom = await PutAsync(retention: TimeSpan.FromDays(2));

        Assert.Equal(Start.AddDays(1), tooShort.ExpiresAt);
        Assert.Equal(Start.AddDays(30), tooLong.ExpiresAt);
        Assert.Equal(Start.AddDays(2), custom.ExpiresAt);
    }

    [Fact]
    public async Task List_ReturnsOnlyTheOwnersMetadata_NewestFirst()
    {
        var first = await PutAsync();
        Clock.Advance(TimeSpan.FromMinutes(1));
        var second = await PutAsync();
        await PutAsync(owner: "bob");

        var list = await Store.ListAsync("t1", "alice", Ct);

        Assert.Equal([second.MediaId, first.MediaId], list.Select(r => r.MediaId));
        Assert.All(list, r => Assert.Equal("alice", r.OwnerUserId));
    }

    [Fact]
    public async Task Access_IsAHostToken_BoundToTheMediaAndTheOwner_AndEndsWithTheMedia()
    {
        var record = await PutAsync();
        var protector = new HmacUserMediaTokenProtector(RandomNumberGenerator.GetBytes(32));
        var store = new ObjectStorageUserMediaStore(Resolver, Records, Options, protector, Clock);

        var grant = await store.CreateAccessAsync("t1", "alice", record.MediaId, UserMediaDisposition.Attachment, TimeSpan.FromMinutes(5), Ct);

        Assert.NotNull(grant);
        Assert.Equal(UserMediaAccessMode.HostToken, grant.Mode);
        Assert.Null(grant.Url);
        Assert.Equal(Start.AddMinutes(5), grant.ExpiresAt);
        var payload = protector.Unprotect(grant.Token!);
        Assert.Equal(new UserMediaTokenPayload("t1", "alice", record.MediaId, UserMediaDisposition.Attachment, Start.AddMinutes(5)), payload);

        var longGrant = await store.CreateAccessAsync("t1", "alice", record.MediaId, UserMediaDisposition.Inline, TimeSpan.FromDays(3), Ct);
        Assert.Equal(Start.AddHours(1), longGrant!.ExpiresAt);
    }

    private static async Task<byte[]> ReadAllAsync(Stream stream)
    {
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, Ct);
        return buffer.ToArray();
    }
}

/// <summary>The contract on the in-memory provider double.</summary>
public sealed class InMemoryUserMediaStoreContractTests : UserMediaStoreContractTests
{
    protected override Task<IObjectStorage> CreateStorageAsync() => Task.FromResult<IObjectStorage>(new InMemoryObjectStorage("storage-inmemory"));
}

/// <summary>The contract on a provider whose read streams cannot seek, as cloud response streams cannot.</summary>
public sealed class ForwardOnlyUserMediaStoreContractTests : UserMediaStoreContractTests
{
    protected override Task<IObjectStorage> CreateStorageAsync()
        => Task.FromResult<IObjectStorage>(new ForwardOnlyObjectStorage(new InMemoryObjectStorage("storage-forward")));
}

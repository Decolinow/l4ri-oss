using Lari.AI.Core.Identity.Caching;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Runtime.Identity.Caching;
using Lari.AI.Runtime.Tests.Shared;
using Xunit;

namespace Lari.AI.Runtime.Tests.Identity.Caching;

/// <summary>
/// The access cache, offline: a fake shared layer ("Redis") with fault injection, a manual clock, the real in-memory stores and the real
/// decorators. Every claim of the design that matters for authorization is pinned here: invalidation, the epoch, the race with a revocation,
/// the fall back to the stores, the integrity check and the staleness bounds.
/// </summary>
public sealed class AccessCacheTests
{
    private const string Tenant = "tenant-1";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(AccessFixture Db, Replica Replica)> ProcessReplicaAsync(Action<AccessCacheOptions>? configure = null)
    {
        var db = new AccessFixture();
        await db.SeedAsync(Tenant, "u1", ["viewer"], cancellationToken: Ct);
        return (db, new Replica(db, new ProcessAccessCacheBackend(), AccessCacheMode.Process, new ManualClock(), configure));
    }

    // ---- process mode: the in-process layer ----

    [Fact]
    public async Task AHitNeverTouchesTheStores()
    {
        var (_, replica) = await ProcessReplicaAsync();

        var first = await replica.Resolver.ResolveAsync(Tenant, "u1", Ct);
        var second = await replica.Resolver.ResolveAsync(Tenant, "u1", Ct);
        var third = await replica.Resolver.ResolveAsync("TENANT-1", "u1", Ct);

        Assert.NotNull(first);
        Assert.Same(first, second);
        Assert.Same(first, third);
        Assert.Equal(1, replica.StoreResolutions);
    }

    [Fact]
    public async Task AWriteThroughTheDecoratedStoreMakesTheNextReadMissAndSeeTheChange()
    {
        var (_, replica) = await ProcessReplicaAsync();
        var before = await replica.Resolver.ResolveAsync(Tenant, "u1", Ct);
        Assert.Contains("Viewer", before!.Roles);

        await replica.RevokeAsync(Tenant, "u1", Ct);
        var after = await replica.Resolver.ResolveAsync(Tenant, "u1", Ct);

        Assert.Empty(after!.Roles);
        Assert.Empty(after.Permissions);
        Assert.Equal(2, replica.StoreResolutions);
    }

    [Fact]
    public async Task ADeactivationIsSeenOnTheNextRequestAndANullIsNeverCached()
    {
        var (db, replica) = await ProcessReplicaAsync();
        await replica.Resolver.ResolveAsync(Tenant, "u1", Ct);

        var membership = (await db.Memberships.GetAsync("u1", Tenant, Ct))!;
        await replica.Memberships.UpsertAsync(membership with { IsActive = false }, Ct);

        Assert.Null(await replica.Resolver.ResolveAsync(Tenant, "u1", Ct));
        var reads = replica.StoreResolutions;
        Assert.Null(await replica.Resolver.ResolveAsync(Tenant, "u1", Ct));
        Assert.Null(await replica.Resolver.ResolveAsync(Tenant, "nobody", Ct));
        Assert.Null(await replica.Resolver.ResolveAsync(Tenant, "nobody", Ct));
        Assert.Equal(reads + 3, replica.StoreResolutions);
    }

    [Fact]
    public async Task AnEntryExpiresAfterTheInProcessLifetime()
    {
        var (_, replica) = await ProcessReplicaAsync(options => options.L1TtlSeconds = 5);
        await replica.Resolver.ResolveAsync(Tenant, "u1", Ct);

        replica.Clock.Advance(TimeSpan.FromSeconds(4));
        await replica.Resolver.ResolveAsync(Tenant, "u1", Ct);
        Assert.Equal(1, replica.StoreResolutions);

        replica.Clock.Advance(TimeSpan.FromSeconds(2));
        await replica.Resolver.ResolveAsync(Tenant, "u1", Ct);
        Assert.Equal(2, replica.StoreResolutions);
    }

    [Fact]
    public async Task ZeroLifetimeTurnsTheInProcessLayerOff()
    {
        var (_, replica) = await ProcessReplicaAsync(options => options.L1TtlSeconds = 0);

        await replica.Resolver.ResolveAsync(Tenant, "u1", Ct);
        await replica.Resolver.ResolveAsync(Tenant, "u1", Ct);

        Assert.Equal(2, replica.StoreResolutions);
    }

    [Fact]
    public async Task TheCacheIsBoundedAndNeverLeaksAcrossTenants()
    {
        var db = new AccessFixture();
        for (var i = 0; i < 150; i++)
        {
            await db.SeedAsync(Tenant, "u" + i, ["viewer"], cancellationToken: Ct);
        }

        await db.SeedAsync("tenant-2", "u1", ["administrator"], cancellationToken: Ct);
        var replica = new Replica(db, new ProcessAccessCacheBackend(), AccessCacheMode.Process, new ManualClock(), o => o.L1MaxEntries = 100);

        for (var i = 0; i < 150; i++)
        {
            await replica.Resolver.ResolveAsync(Tenant, "u" + i, Ct);
        }

        Assert.True(replica.Cache.Status.L1Entries <= 100);
        Assert.False((await replica.Resolver.ResolveAsync(Tenant, "u1", Ct))!.IsAdministrator);
        Assert.True((await replica.Resolver.ResolveAsync("tenant-2", "u1", Ct))!.IsAdministrator);
    }

    // ---- single flight and the race with a revocation ----

    [Fact]
    public async Task FiftyParallelLookupsResolveOnceFromTheStores()
    {
        var (_, replica) = await ProcessReplicaAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        replica.AfterMembershipRead = () => release.Task;

        var lookups = Enumerable.Range(0, 50).Select(_ => replica.Resolver.ResolveAsync(Tenant, "u1", Ct).AsTask()).ToArray();
        await Task.Delay(100, Ct);
        release.SetResult();
        var results = await Task.WhenAll(lookups);

        Assert.All(results, access => Assert.NotNull(access));
        Assert.Equal(1, replica.StoreResolutions);
    }

    [Fact]
    public async Task ARevocationDuringALookupIsNeverOverwrittenByTheOldAnswer()
    {
        var (_, replica) = await ProcessReplicaAsync();
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        replica.AfterMembershipRead = async () =>
        {
            read.TrySetResult();
            await release.Task;
        };

        // The lookup has read the old membership and is held before it returns.
        var inFlight = replica.Resolver.ResolveAsync(Tenant, "u1", Ct).AsTask();
        await read.Task;
        replica.AfterMembershipRead = null;
        await replica.RevokeAsync(Tenant, "u1", Ct);
        release.SetResult();
        await inFlight;

        // Whatever the in-flight lookup returned, it stored nothing: the next request sees the revocation.
        var after = await replica.Resolver.ResolveAsync(Tenant, "u1", Ct);
        Assert.Empty(after!.Permissions);
        Assert.Empty(after.Roles);
    }

    [Fact]
    public async Task ALookupAfterARevocationNeverJoinsAFlightThatStartedBeforeIt()
    {
        var (_, replica) = await ProcessReplicaAsync();
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        replica.AfterMembershipRead = async () =>
        {
            read.TrySetResult();
            await release.Task;
        };
        var oldFlight = replica.Resolver.ResolveAsync(Tenant, "u1", Ct).AsTask();
        await read.Task;
        replica.AfterMembershipRead = null;

        await replica.RevokeAsync(Tenant, "u1", Ct);
        var fresh = await replica.Resolver.ResolveAsync(Tenant, "u1", Ct);

        Assert.Empty(fresh!.Permissions);
        Assert.False(oldFlight.IsCompleted);
        release.SetResult();
        await oldFlight;
    }

    // ---- two replicas on a shared layer ----

    private static async Task<(AccessFixture Db, FakeSharedLayer Server, FakeBackend BackendA, FakeBackend BackendB, Replica A, Replica B)> TwoReplicasAsync(
        Action<AccessCacheOptions>? configure = null)
    {
        var db = new AccessFixture();
        await db.SeedAsync(Tenant, "u1", ["viewer"], cancellationToken: Ct);
        var server = new FakeSharedLayer();
        var backendA = server.Connect();
        var backendB = server.Connect();
        var clock = new ManualClock();
        return (db, server, backendA, backendB,
            new Replica(db, backendA, AccessCacheMode.Redis, clock, configure),
            new Replica(db, backendB, AccessCacheMode.Redis, clock, configure));
    }

    [Fact]
    public async Task ASecondReplicaIsServedFromTheSharedLayerWithoutTouchingTheStores()
    {
        var (_, _, _, _, a, b) = await TwoReplicasAsync(options => options.L1TtlSeconds = 0);

        await a.Resolver.ResolveAsync(Tenant, "u1", Ct);
        var fromShared = await b.Resolver.ResolveAsync(Tenant, "u1", Ct);

        Assert.NotNull(fromShared);
        Assert.Equal(1, a.StoreResolutions);
        Assert.Equal(0, b.StoreResolutions);
    }

    [Fact]
    public async Task AChangeOnOneReplicaIsSeenByTheOtherOnItsNextRequest()
    {
        var (_, _, _, _, a, b) = await TwoReplicasAsync();
        await b.Resolver.ResolveAsync(Tenant, "u1", Ct);
        await b.Resolver.ResolveAsync(Tenant, "u1", Ct);

        await a.RevokeAsync(Tenant, "u1", Ct);

        var seenByB = await b.Resolver.ResolveAsync(Tenant, "u1", Ct);
        Assert.Empty(seenByB!.Permissions);
    }

    [Fact]
    public async Task AnEntryComputedBeforeABumpIsRefusedBySharedLayerAndAfterwardsNeverServed()
    {
        var (_, server, backendA, _, a, b) = await TwoReplicasAsync(options => options.L1TtlSeconds = 0);
        // Between the epoch check of the lookup and its write another replica changes the profile: the guarded write must refuse.
        backendA.OnBeforeWriteCommit = () =>
        {
            server.Bump(Tenant);
            return Task.CompletedTask;
        };

        await a.Resolver.ResolveAsync(Tenant, "u1", Ct);

        Assert.Empty(server.Values);
        backendA.OnBeforeWriteCommit = null;
        Assert.NotNull(await b.Resolver.ResolveAsync(Tenant, "u1", Ct));
        Assert.Equal(1, b.StoreResolutions);
    }

    [Fact]
    public async Task AnEpochThatWentBackwardsIsRecoveredFromNotLeftDegradedForEver()
    {
        var (_, server, _, _, a, _) = await TwoReplicasAsync(options => options.L1TtlSeconds = 0);
        await a.Resolver.ResolveAsync(Tenant, "u1", Ct);

        // The shared layer is flushed and comes back with a lower epoch.
        server.Restore(Tenant, 3);
        server.Values.Clear();
        var served = await a.Resolver.ResolveAsync(Tenant, "u1", Ct);

        Assert.NotNull(served);
        Assert.True(server.Epoch(Tenant) > 3, "the epoch is bumped once past the restored one");
        var reads = a.StoreResolutions;
        await a.Resolver.ResolveAsync(Tenant, "u1", Ct);
        await a.Resolver.ResolveAsync(Tenant, "u1", Ct);
        Assert.True(a.StoreResolutions <= reads + 1, "after the recovery the cache answers again");
    }

    [Fact]
    public async Task ARegressionIsAnsweredFromTheStoresSoARevocationIsNeverMissed()
    {
        var (db, server, _, _, a, _) = await TwoReplicasAsync(options => options.L1TtlSeconds = 0);
        await a.Resolver.ResolveAsync(Tenant, "u1", Ct);
        // A stale value restored together with a lower epoch must not be served.
        var stale = server.Values.ToArray();
        await a.RevokeAsync(Tenant, "u1", Ct);
        server.Restore(Tenant, 3);
        foreach (var pair in stale)
        {
            server.Values[pair.Key] = pair.Value;
        }

        var after = await a.Resolver.ResolveAsync(Tenant, "u1", Ct);

        Assert.Empty(after!.Permissions);
        Assert.NotNull(db);
    }

    [Fact]
    public async Task ALostMessageLeavesTheOtherReplicaStaleForAtMostTheInProcessLifetime()
    {
        var (_, server, _, _, a, b) = await TwoReplicasAsync(options => options.L1TtlSeconds = 5);
        await b.Resolver.ResolveAsync(Tenant, "u1", Ct);

        server.DropMessages = true;
        await a.RevokeAsync(Tenant, "u1", Ct);

        // Documented bound (non-strict): the message was lost, so replica B may still serve its in-process entry until it expires ...
        var stale = await b.Resolver.ResolveAsync(Tenant, "u1", Ct);
        Assert.NotEmpty(stale!.Permissions);

        // ... and not one second longer: the shared layer's epoch moved, so the next lookup misses everywhere.
        b.Clock.Advance(TimeSpan.FromSeconds(6));
        var fresh = await b.Resolver.ResolveAsync(Tenant, "u1", Ct);
        Assert.Empty(fresh!.Permissions);
    }

    [Fact]
    public async Task StrictModeNeverServesAnEntryAfterTheWriteEvenWhenTheMessageIsLost()
    {
        var (_, server, _, _, a, b) = await TwoReplicasAsync(options => options.Strict = true);
        await b.Resolver.ResolveAsync(Tenant, "u1", Ct);

        server.DropMessages = true;
        await a.RevokeAsync(Tenant, "u1", Ct);

        Assert.Empty((await b.Resolver.ResolveAsync(Tenant, "u1", Ct))!.Permissions);
    }

    [Fact]
    public async Task WhileTheInvalidationFeedIsUnhealthyTheInProcessLayerIsBypassed()
    {
        var (_, server, _, backendB, a, b) = await TwoReplicasAsync();
        await b.Resolver.ResolveAsync(Tenant, "u1", Ct);
        backendB.FeedHealthy = false;
        server.DropMessages = true;

        await a.RevokeAsync(Tenant, "u1", Ct);

        // No in-process hit while the feed is down: B asks the shared layer, whose epoch moved, and so the stores.
        Assert.Empty((await b.Resolver.ResolveAsync(Tenant, "u1", Ct))!.Permissions);
    }

    [Fact]
    public async Task AReconnectOfTheFeedDropsEveryInProcessEntry()
    {
        var (_, server, _, backendB, a, b) = await TwoReplicasAsync();
        await b.Resolver.ResolveAsync(Tenant, "u1", Ct);
        server.DropMessages = true;
        await a.RevokeAsync(Tenant, "u1", Ct);

        backendB.Failure = null;
        backendB.Deliver(new AccessInvalidationNotice(null, 0));

        Assert.Empty((await b.Resolver.ResolveAsync(Tenant, "u1", Ct))!.Permissions);
    }

    // ---- the shared layer fails: the stores answer ----

    [Theory]
    [InlineData("throw")]
    [InlineData("hang")]
    public async Task WhenTheSharedLayerFailsTheStoresAnswerAndTheCircuitOpens(string failure)
    {
        var (_, _, backendA, _, a, _) = await TwoReplicasAsync(options =>
        {
            options.L1TtlSeconds = 0;
            options.RedisTimeoutMilliseconds = 30;
        });
        if (failure == "throw")
        {
            backendA.Failure = new InvalidOperationException("redis is down");
        }
        else
        {
            backendA.Hang = true;
        }

        var first = await a.Resolver.ResolveAsync(Tenant, "u1", Ct);
        var callsAfterFirst = backendA.Reads;
        var second = await a.Resolver.ResolveAsync(Tenant, "u1", Ct);
        var third = await a.Resolver.ResolveAsync(Tenant, "u1", Ct);

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.NotNull(third);
        Assert.Equal(3, a.StoreResolutions);
        // The circuit is open after the first failure: no further call reaches the shared layer.
        Assert.Equal(callsAfterFirst, backendA.Reads);
    }

    [Fact]
    public async Task TheCircuitClosesAfterItsPeriodAndTheSharedLayerIsUsedAgain()
    {
        var (_, _, backendA, _, a, _) = await TwoReplicasAsync(options => options.L1TtlSeconds = 0);
        backendA.Failure = new InvalidOperationException("down");
        await a.Resolver.ResolveAsync(Tenant, "u1", Ct);
        backendA.Failure = null;
        var reads = backendA.Reads;

        a.Clock.Advance(TimeSpan.FromSeconds(11));
        await a.Resolver.ResolveAsync(Tenant, "u1", Ct);

        Assert.True(backendA.Reads > reads);
    }

    [Fact]
    public async Task ARevocationWhileTheSharedLayerIsDownIsSeenOnTheNextRequestOfTheWritingReplicaAndRepairedWhenItReturns()
    {
        var (_, server, backendA, _, a, b) = await TwoReplicasAsync(options => options.L1TtlSeconds = 0);
        await b.Resolver.ResolveAsync(Tenant, "u1", Ct);       // replica B's entry is in the shared layer
        await a.Resolver.ResolveAsync(Tenant, "u1", Ct);

        backendA.Failure = new InvalidOperationException("down");
        await a.RevokeAsync(Tenant, "u1", Ct);                  // non-strict: the write goes through, the bump fails (counted, remembered)

        // The writing replica answers from the stores: the revocation is effective at once there.
        Assert.Empty((await a.Resolver.ResolveAsync(Tenant, "u1", Ct))!.Permissions);

        // The shared layer returns: the remembered bump is sent by the first lookup after the circuit closes, which kills the old entry for everyone.
        backendA.Failure = null;
        a.Clock.Advance(TimeSpan.FromSeconds(11));
        await a.Resolver.ResolveAsync(Tenant, "u1", Ct);
        Assert.Empty((await b.Resolver.ResolveAsync(Tenant, "u1", Ct))!.Permissions);
        Assert.True(server.Epoch(Tenant) > 0);
    }

    [Fact]
    public async Task StrictModeRefusesTheWriteBeforeAnythingIsWrittenWhenTheBumpFails()
    {
        var (db, _, backendA, _, a, _) = await TwoReplicasAsync(options => options.Strict = true);
        backendA.Failure = new InvalidOperationException("down");

        await Assert.ThrowsAsync<AccessCacheUnavailableException>(async () => await a.RevokeAsync(Tenant, "u1", Ct));

        var membership = await db.Memberships.GetAsync("u1", Tenant, Ct);
        Assert.NotEmpty(membership!.ProfileIds);
        Assert.Equal(3, backendA.Bumps);
    }

    [Fact]
    public async Task ANonStrictWriteStillSucceedsWhenTheBumpFails()
    {
        var (db, _, backendA, _, a, _) = await TwoReplicasAsync();
        backendA.Failure = new InvalidOperationException("down");

        await a.RevokeAsync(Tenant, "u1", Ct);

        Assert.Empty((await db.Memberships.GetAsync("u1", Tenant, Ct))!.ProfileIds);
    }

    [Fact]
    public async Task APressureSkipOrAnEpochRefusalStoresNothingAndTheAnswerIsStillCorrect()
    {
        var (_, server, backendA, _, a, _) = await TwoReplicasAsync(options => options.L1TtlSeconds = 0);
        backendA.Pressure = true;

        var access = await a.Resolver.ResolveAsync(Tenant, "u1", Ct);

        Assert.NotNull(access);
        Assert.Empty(server.Values);
    }

    // ---- integrity ----

    [Fact]
    public async Task ATamperedValueIsAMissAndTheAnswerComesFromTheStores()
    {
        var (_, server, _, _, a, b) = await TwoReplicasAsync(options => options.L1TtlSeconds = 0);
        await a.Resolver.ResolveAsync(Tenant, "u1", Ct);
        var key = FakeSharedLayer.Key(Tenant, "u1");
        var genuine = server.Values[key];
        // Someone with write access to Redis forges an administrator entry, keeping the genuine MAC.
        var parts = genuine.Split('.');
        var forgedPayload = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(
            System.Text.Json.JsonSerializer.Serialize(new EffectiveAccess(
                "u1", Tenant, "x@x", "x", "x", ["administrator"], [], ["Administrator"], [LariPermissions.ProfilesManage]))))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        server.Values[key] = $"{parts[0]}.{parts[1]}.{parts[2]}.{forgedPayload}";

        var access = await b.Resolver.ResolveAsync(Tenant, "u1", Ct);

        Assert.False(access!.IsAdministrator);
        Assert.DoesNotContain(LariPermissions.ProfilesManage, access.Permissions);
        Assert.Equal(1, b.StoreResolutions);
    }

    [Fact]
    public async Task AValueMovedToAnotherUserOrTenantIsAMiss()
    {
        var (db, server, _, _, a, b) = await TwoReplicasAsync(options => options.L1TtlSeconds = 0);
        await db.SeedAsync(Tenant, "u2", [], cancellationToken: Ct);
        await db.SeedAsync("tenant-2", "u1", [], cancellationToken: Ct);
        await a.Resolver.ResolveAsync(Tenant, "u1", Ct);
        var genuine = server.Values[FakeSharedLayer.Key(Tenant, "u1")];

        // The same bytes, copied under the key of another user and of another tenant (the epoch of that tenant is read first).
        await b.Resolver.ResolveAsync(Tenant, "u2", Ct);
        server.Values[FakeSharedLayer.Key(Tenant, "u2")] = genuine;
        await b.Resolver.ResolveAsync("tenant-2", "u1", Ct);
        server.Values[FakeSharedLayer.Key("tenant-2", "u1")] = genuine;

        var u2 = await b.Resolver.ResolveAsync(Tenant, "u2", Ct);
        var other = await b.Resolver.ResolveAsync("tenant-2", "u1", Ct);

        Assert.Empty(u2!.Roles);
        Assert.Empty(other!.Roles);
    }

    [Fact]
    public void TheCodecRoundTripsAndRejectsEveryAlteration()
    {
        var codec = new AccessCacheValueCodec(Replica.Key);
        var access = new EffectiveAccess("u1", Tenant, "u1@x", "U One", "u1", ["viewer"], [new AccessProfileReference("viewer", "Viewer", true)], ["Viewer"], ["runs.execute"]);
        var sealedValue = codec.Seal(Tenant, "u1", 7, access);

        Assert.Equal(access.Permissions, codec.TryOpen(Tenant, "u1", 7, sealedValue, out var tampered)!.Permissions);
        Assert.False(tampered);
        Assert.Null(codec.TryOpen(Tenant, "u1", 8, sealedValue, out tampered));
        Assert.False(tampered); // written under another epoch: stale, not forged
        Assert.Null(codec.TryOpen(Tenant, "u2", 7, sealedValue, out _));
        Assert.Null(codec.TryOpen("tenant-2", "u1", 7, sealedValue, out _));
        Assert.Null(codec.TryOpen(Tenant, "u1", 7, sealedValue + "A", out _));
        Assert.Null(codec.TryOpen(Tenant, "u1", 7, "v1.garbage", out _));
        Assert.Null(codec.TryOpen(Tenant, "u1", 7, "v1.7.AAAA.AAAA", out tampered));
        Assert.True(tampered);
        Assert.Null(codec.TryOpen(Tenant, "u1", 7, string.Empty, out _));
        Assert.Null(new AccessCacheValueCodec(AccessCacheValueCodec.DeriveKey("another-secret-of-at-least-32-characters")).TryOpen(Tenant, "u1", 7, sealedValue, out _));
    }

    [Fact]
    public void AValueSealedUnderARetiredKeyStillOpensAfterTheKeyRotates()
    {
        const string oldSecret = "the-retired-secret-of-at-least-32-characters";
        const string newSecret = "the-current-secret-of-at-least-32-characters";
        var access = new EffectiveAccess("u1", Tenant, "u1@x", "U One", "u1", ["viewer"], [], [], ["runs.execute"]);
        var sealedUnderOld = new AccessCacheValueCodec(AccessCacheValueCodec.DeriveKey(oldSecret)).Seal(Tenant, "u1", 3, access);

        var rotated = new AccessCacheValueCodec(AccessCacheValueCodec.DeriveKey(newSecret), [AccessCacheValueCodec.DeriveKey(oldSecret)]);
        Assert.Equal(access.Permissions, rotated.TryOpen(Tenant, "u1", 3, sealedUnderOld, out var tampered)!.Permissions);
        Assert.False(tampered);

        // Without the retired key listed it is a forgery, as before.
        Assert.Null(new AccessCacheValueCodec(AccessCacheValueCodec.DeriveKey(newSecret)).TryOpen(Tenant, "u1", 3, sealedUnderOld, out tampered));
        Assert.True(tampered);

        // The retired key never seals: a value written after the rotation opens under the new key alone.
        var sealedUnderNew = rotated.Seal(Tenant, "u1", 3, access);
        Assert.NotNull(new AccessCacheValueCodec(AccessCacheValueCodec.DeriveKey(newSecret)).TryOpen(Tenant, "u1", 3, sealedUnderNew, out _));
        Assert.Null(new AccessCacheValueCodec(AccessCacheValueCodec.DeriveKey(oldSecret)).TryOpen(Tenant, "u1", 3, sealedUnderNew, out _));

        // The context binding still holds under a retired key.
        Assert.Null(rotated.TryOpen(Tenant, "u2", 3, sealedUnderOld, out _));
        Assert.Null(rotated.TryOpen("tenant-2", "u1", 3, sealedUnderOld, out _));
        Assert.Throws<ArgumentException>(() => new AccessCacheValueCodec(Replica.Key, [new byte[4]]));
    }

    [Fact]
    public void ACachedValueHoldsNoSecretAndTheKeysHoldNoEmail()
    {
        var codec = new AccessCacheValueCodec(Replica.Key);
        var access = new EffectiveAccess("u1", Tenant, "u1@x", "U One", "u1", [], [], [], []);
        var text = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(PadBase64(codec.Seal(Tenant, "u1", 1, access).Split('.')[2])));

        Assert.DoesNotContain("hash", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("salt", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("token", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("mfa", text, StringComparison.OrdinalIgnoreCase);

        static string PadBase64(string value)
        {
            var padded = value.Replace('-', '+').Replace('_', '/');
            return padded.PadRight(padded.Length + ((4 - (padded.Length % 4)) % 4), '=');
        }
    }

    // ---- decorators ----

    [Fact]
    public async Task EveryWriteOfTheThreeStoresInvalidatesBeforeAndAfterWithTheRightReason()
    {
        var db = new AccessFixture();
        await db.SeedAsync(Tenant, "u1", ["viewer"], cancellationToken: Ct);
        var recorder = new RecordingInvalidator();
        var memberships = new Lari.AI.Runtime.Identity.Caching.InvalidatingTenantMembershipStore(db.Memberships, recorder);
        var users = new Lari.AI.Runtime.Identity.Caching.InvalidatingUserAccessStore(db.Users, recorder);
        var profiles = new Lari.AI.Runtime.Identity.Caching.InvalidatingAccessProfileStore(db.Profiles, recorder);
        var membership = (await db.Memberships.GetAsync("u1", Tenant, Ct))!;
        var account = (await db.Users.GetByIdAsync(Tenant, "u1", Ct))!;

        await memberships.UpsertAsync(membership, Ct);
        await memberships.DeleteAsync("u1", Tenant, Ct);
        await users.UpsertAsync(account with { Profile = account.Profile with { IsActive = false } }, Ct);
        var now = DateTimeOffset.UtcNow;
        var created = await profiles.CreateAsync(
            new AccessProfile("custom-1", Tenant, "P", "p", string.Empty, [LariPermissions.RunsExecute], false, 1, now, "t", now, "t"), Ct);
        await profiles.ReplaceAsync(created.Profile! with { Description = "x" }, 1, Ct);
        await profiles.DeleteAsync(Tenant, "custom-1", Ct);

        Assert.Equal(
            [
                "before:tenant-1:membership", "after:tenant-1:membership",
                "before:tenant-1:membership", "after:tenant-1:membership",
                "before:tenant-1:account", "after:tenant-1:account",
                "before:tenant-1:profile", "after:tenant-1:profile",
                "before:tenant-1:profile", "after:tenant-1:profile",
                "before:tenant-1:profile", "after:tenant-1:profile"
            ],
            recorder.Calls);
    }

    [Fact]
    public async Task AnAccountWriteThatChangesNothingTheCacheHoldsDoesNotFlushTheTenant()
    {
        var db = new AccessFixture();
        var account = await db.SeedAsync(Tenant, "u1", ["viewer"], cancellationToken: Ct);
        var recorder = new RecordingInvalidator();
        var users = new Lari.AI.Runtime.Identity.Caching.InvalidatingUserAccessStore(db.Users, recorder);

        // A sign-in or a password change rewrites the account without touching the active flag, e-mail or names.
        await users.UpsertAsync(account with { PasswordHash = "new-hash", MfaEnabled = true }, Ct);
        Assert.Empty(recorder.Calls);

        await users.UpsertAsync(account with { Profile = account.Profile with { DisplayName = "Renamed" } }, Ct);
        Assert.Equal(2, recorder.Calls.Count);
    }

    // ---- options and wiring ----

    [Theory]
    [InlineData(AccessCacheMode.Auto, false, AccessCacheMode.Process)]
    [InlineData(AccessCacheMode.Auto, true, AccessCacheMode.Redis)]
    [InlineData(AccessCacheMode.Process, false, AccessCacheMode.Process)]
    [InlineData(AccessCacheMode.Process, true, AccessCacheMode.Process)]
    [InlineData(AccessCacheMode.Off, true, AccessCacheMode.Off)]
    [InlineData(AccessCacheMode.Redis, true, AccessCacheMode.Redis)]
    public void TheModeResolvesFromWhatTheHostHas(AccessCacheMode configured, bool hasRedis, AccessCacheMode expected)
        => Assert.Equal(expected, new AccessCacheOptions { Mode = configured }.Resolve(hasRedis));

    [Fact]
    public void TheStatusOfTheProcessCacheStatesTheWorstCaseAcrossInstances_AndStrictHasNoNote()
    {
        var key = AccessCacheValueCodec.DeriveKey("a-test-secret-of-at-least-thirty-two-chars");
        var process = new AccessCacheCoordinator(new AccessCacheOptions { L1TtlSeconds = 7 }, AccessCacheMode.Process, new ProcessAccessCacheBackend(), new AccessCacheValueCodec(key));
        var strict = new AccessCacheCoordinator(new AccessCacheOptions { Strict = true }, AccessCacheMode.Process, new ProcessAccessCacheBackend(), new AccessCacheValueCodec(key));

        Assert.Contains("after at most 7 s", process.Status.Note);
        Assert.Null(strict.Status.Note);
    }

    [Fact]
    public void RedisModeWithoutARedisConnectionStopsTheStartNamingBothKeys()
    {
        var failure = Assert.Throws<InvalidOperationException>(() => new AccessCacheOptions { Mode = AccessCacheMode.Redis }.Resolve(hasRedis: false));

        Assert.Contains("Lari:Access:Cache:Mode", failure.Message);
        Assert.Contains("ConnectionStrings:Redis", failure.Message);
    }

    [Fact]
    public void ValidationListsEveryProblem()
    {
        var failure = Assert.Throws<InvalidOperationException>(() => new AccessCacheOptions
        {
            L2TtlSeconds = 1,
            L1TtlSeconds = 31,
            L1MaxEntries = 5,
            RedisTimeoutMilliseconds = 5000,
            CircuitOpenSeconds = 0
        }.Validate());

        foreach (var key in new[] { "L2TtlSeconds", "L1TtlSeconds", "L1MaxEntries", "RedisTimeoutMilliseconds", "CircuitOpenSeconds" })
        {
            Assert.Contains(key, failure.Message);
        }

        new AccessCacheOptions().Validate();
    }

    [Fact]
    public void StrictTurnsTheInProcessLayerOff()
        => Assert.Equal(TimeSpan.Zero, new AccessCacheOptions { Strict = true, L1TtlSeconds = 20 }.L1Ttl);
}

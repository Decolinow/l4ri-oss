using Lari.AI.Core.Shared.Concurrency;
using Lari.AI.Distribution.Application;
using Lari.AI.Distribution.Contracts;
using Lari.AI.Distribution.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Distribution.Tests;

public sealed class TenantClaimSignerTests
{
    private const string ServiceToken = "super-secret-service-token";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Sign_then_VerifyAsync_round_trips_with_the_same_token()
    {
        var signer = new TenantClaimSigner();

        var claim = signer.Sign("tenant-a", "retrieval", "search", "cluster-a", ServiceToken);

        var result = await signer.VerifyAsync(claim, ServiceToken, Ct);
        Assert.True(result.IsValid);
        Assert.Null(result.FailureReason);
    }

    [Fact]
    public async Task VerifyAsync_rejects_an_expired_claim_before_reaching_the_store()
    {
        var time = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var store = new RecordingStore();
        var signer = new TenantClaimSigner(TimeSpan.FromSeconds(30), time, store);

        var claim = signer.Sign("tenant-a", "retrieval", "search", "cluster-a", ServiceToken);
        time.Advance(TimeSpan.FromSeconds(31));

        var result = await signer.VerifyAsync(claim, ServiceToken, Ct);
        Assert.False(result.IsValid);
        Assert.Contains("expired", result.FailureReason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, store.Calls);
    }

    [Fact]
    public async Task VerifyAsync_rejects_a_tampered_field()
    {
        var signer = new TenantClaimSigner();

        var claim = signer.Sign("tenant-a", "retrieval", "search", "cluster-a", ServiceToken);
        var tampered = claim with { TenantId = "tenant-b" };

        var result = await signer.VerifyAsync(tampered, ServiceToken, Ct);
        Assert.False(result.IsValid);
        Assert.Contains("invalid", result.FailureReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task VerifyAsync_rejects_the_wrong_service_token()
    {
        var signer = new TenantClaimSigner();

        var claim = signer.Sign("tenant-a", "retrieval", "search", "cluster-a", ServiceToken);

        var result = await signer.VerifyAsync(claim, "a-different-token", Ct);
        Assert.False(result.IsValid);
        Assert.Contains("invalid", result.FailureReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task VerifyAsync_does_not_consume_the_nonce_of_a_badly_signed_claim()
    {
        var store = new RecordingStore();
        var signer = new TenantClaimSigner(replayStore: store);
        var claim = signer.Sign("tenant-a", "retrieval", "search", "cluster-a", ServiceToken);

        Assert.False((await signer.VerifyAsync(claim, "a-different-token", Ct)).IsValid);
        Assert.Equal(0, store.Calls);
        Assert.True((await signer.VerifyAsync(claim, ServiceToken, Ct)).IsValid);
    }

    [Fact]
    public async Task VerifyAsync_rejects_a_replayed_nonce_even_though_the_claim_is_still_valid()
    {
        var signer = new TenantClaimSigner();
        var claim = signer.Sign("tenant-a", "retrieval", "search", "cluster-a", ServiceToken);

        Assert.True((await signer.VerifyAsync(claim, ServiceToken, Ct)).IsValid);
        var second = await signer.VerifyAsync(claim, ServiceToken, Ct);

        Assert.False(second.IsValid);
        Assert.Equal(TenantClaimFailureKind.Rejected, second.Kind);
        Assert.Contains("replay", second.FailureReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Two_signers_sharing_a_store_reject_a_claim_the_other_already_accepted()
    {
        var shared = new InMemoryClaimReplayStore();
        var replicaA = new TenantClaimSigner(replayStore: shared);
        var replicaB = new TenantClaimSigner(replayStore: shared);
        var claim = replicaA.Sign("tenant-a", "retrieval", "search", "cluster-a", ServiceToken);

        Assert.True((await replicaA.VerifyAsync(claim, ServiceToken, Ct)).IsValid);
        Assert.False((await replicaB.VerifyAsync(claim, ServiceToken, Ct)).IsValid);
    }

    [Fact]
    public async Task Two_signers_with_separate_in_memory_stores_each_accept_the_claim_once()
    {
        // The documented limit of the default store: replicas do not see each other.
        var replicaA = new TenantClaimSigner();
        var replicaB = new TenantClaimSigner();
        var claim = replicaA.Sign("tenant-a", "retrieval", "search", "cluster-a", ServiceToken);

        Assert.True((await replicaA.VerifyAsync(claim, ServiceToken, Ct)).IsValid);
        Assert.True((await replicaB.VerifyAsync(claim, ServiceToken, Ct)).IsValid);
    }

    [Fact]
    public async Task A_restarted_signer_on_a_surviving_store_still_rejects_the_unexpired_claim()
    {
        var survivingStore = new InMemoryClaimReplayStore();
        var before = new TenantClaimSigner(replayStore: survivingStore);
        var claim = before.Sign("tenant-a", "retrieval", "search", "cluster-a", ServiceToken);
        Assert.True((await before.VerifyAsync(claim, ServiceToken, Ct)).IsValid);

        var afterRestart = new TenantClaimSigner(replayStore: survivingStore);

        Assert.False((await afterRestart.VerifyAsync(claim, ServiceToken, Ct)).IsValid);
    }

    [Fact]
    public async Task Concurrent_presentations_admit_exactly_one()
    {
        var shared = new InMemoryClaimReplayStore();
        var signers = Enumerable.Range(0, 8).Select(_ => new TenantClaimSigner(replayStore: shared)).ToArray();
        var claim = signers[0].Sign("tenant-a", "retrieval", "search", "cluster-a", ServiceToken);

        var results = await Task.WhenAll(Enumerable.Range(0, 64).Select(i =>
            Task.Run(async () => (await signers[i % signers.Length].VerifyAsync(claim, ServiceToken, Ct)).IsValid, Ct)));

        Assert.Equal(1, results.Count(accepted => accepted));
    }

    [Fact]
    public async Task The_nonce_is_forgotten_only_after_the_claim_expiry_plus_skew()
    {
        var time = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var store = new InMemoryClaimReplayStore(time);
        var skew = TimeSpan.FromSeconds(5);
        var signer = new TenantClaimSigner(TimeSpan.FromSeconds(30), time, store, skew);
        var claim = signer.Sign("tenant-a", "retrieval", "search", "cluster-a", ServiceToken);

        Assert.True((await signer.VerifyAsync(claim, ServiceToken, Ct)).IsValid);

        // Past expiry the claim is rejected by the expiry check, but the nonce is still retained during the skew window.
        time.Advance(TimeSpan.FromSeconds(32));
        Assert.True(await store.TryRegisterAsync("other-scope", "n", time.GetUtcNow().AddSeconds(1), Ct));
        Assert.False(await store.TryRegisterAsync(claim.TargetName, claim.Nonce, claim.ExpiresAt + skew, Ct));

        // After expiry plus skew the key may be purged and registration succeeds again.
        time.Advance(TimeSpan.FromSeconds(4));
        Assert.True(await store.TryRegisterAsync(claim.TargetName, claim.Nonce, claim.ExpiresAt + skew, Ct));
    }

    [Fact]
    public async Task The_replay_scope_is_the_target_name_so_equal_nonces_for_two_targets_do_not_collide()
    {
        var store = new InMemoryClaimReplayStore();
        var expires = DateTimeOffset.UtcNow.AddMinutes(1);

        Assert.True(await store.TryRegisterAsync("cluster-a", "nonce-1", expires, Ct));
        Assert.True(await store.TryRegisterAsync("cluster-b", "nonce-1", expires, Ct));
        Assert.False(await store.TryRegisterAsync("cluster-a", "nonce-1", expires, Ct));
    }

    [Fact]
    public async Task VerifyAsync_registers_the_claim_under_its_target_name_with_expiry_plus_skew()
    {
        var store = new RecordingStore();
        var skew = TimeSpan.FromSeconds(7);
        var signer = new TenantClaimSigner(replayStore: store, clockSkew: skew);
        var claim = signer.Sign("tenant-a", "retrieval", "search", "cluster-a", ServiceToken);

        await signer.VerifyAsync(claim, ServiceToken, Ct);

        Assert.Equal("cluster-a", store.LastScope);
        Assert.Equal(claim.Nonce, store.LastNonce);
        Assert.Equal(claim.ExpiresAt + skew, store.LastExpiresAt);
    }

    [Fact]
    public async Task A_failing_store_fails_closed_with_store_unavailable()
    {
        var signer = new TenantClaimSigner(replayStore: new ThrowingStore());
        var claim = signer.Sign("tenant-a", "retrieval", "search", "cluster-a", ServiceToken);

        var result = await signer.VerifyAsync(claim, ServiceToken, Ct);

        Assert.False(result.IsValid);
        Assert.Equal(TenantClaimFailureKind.ReplayStoreUnavailable, result.Kind);
        Assert.DoesNotContain("redis-secret-detail", result.FailureReason);
    }

    [Fact]
    public async Task A_store_that_never_answers_times_out_and_fails_closed()
    {
        var signer = new TenantClaimSigner(
            replayStore: new HangingStore(), replayStoreTimeout: TimeSpan.FromMilliseconds(50));
        var claim = signer.Sign("tenant-a", "retrieval", "search", "cluster-a", ServiceToken);

        var result = await signer.VerifyAsync(claim, ServiceToken, Ct);

        Assert.Equal(TenantClaimFailureKind.ReplayStoreUnavailable, result.Kind);
    }

    [Fact]
    public async Task A_caller_cancellation_is_not_reported_as_a_store_outage()
    {
        var signer = new TenantClaimSigner(replayStore: new HangingStore());
        var claim = signer.Sign("tenant-a", "retrieval", "search", "cluster-a", ServiceToken);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await signer.VerifyAsync(claim, ServiceToken, cts.Token));
    }

    [Fact]
    public void Sign_binds_the_claim_to_the_target_name()
    {
        var signer = new TenantClaimSigner();

        var claim = signer.Sign("tenant-a", "retrieval", "search", "cluster-a", ServiceToken);

        Assert.Equal("cluster-a", claim.TargetName);
        Assert.Contains("|cluster-a|", claim.SigningPayload());
    }

    [Fact]
    public async Task VerifyAsync_rejects_a_claim_whose_only_change_is_the_target_name()
    {
        // Two targets that share a token must not accept each other's claims.
        var signer = new TenantClaimSigner();
        var claim = signer.Sign("tenant-a", "retrieval", "search", "cluster-a", ServiceToken);

        var retargeted = claim with { TargetName = "cluster-b" };

        var result = await signer.VerifyAsync(retargeted, ServiceToken, Ct);
        Assert.False(result.IsValid);
        Assert.Contains("invalid", result.FailureReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task VerifyAsync_rejects_a_claim_without_a_target_name_as_coming_from_an_old_peer()
    {
        var signer = new TenantClaimSigner();
        var claim = signer.Sign("tenant-a", "retrieval", "search", "cluster-a", ServiceToken);

        var result = await signer.VerifyAsync(claim with { TargetName = string.Empty }, ServiceToken, Ct);
        Assert.False(result.IsValid);
        Assert.Contains("upgrade", result.FailureReason, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void Sign_requires_a_target_name(string targetName)
    {
        var signer = new TenantClaimSigner();

        Assert.ThrowsAny<ArgumentException>(
            () => signer.Sign("tenant-a", "retrieval", "search", targetName, ServiceToken));
    }

    private sealed class RecordingStore : IClaimReplayStore
    {
        public int Calls { get; private set; }
        public string? LastScope { get; private set; }
        public string? LastNonce { get; private set; }
        public DateTimeOffset LastExpiresAt { get; private set; }

        public ValueTask<bool> TryRegisterAsync(
            string scope, string nonce, DateTimeOffset expiresAt, CancellationToken cancellationToken)
        {
            Calls++;
            (LastScope, LastNonce, LastExpiresAt) = (scope, nonce, expiresAt);
            return ValueTask.FromResult(true);
        }
    }

    private sealed class ThrowingStore : IClaimReplayStore
    {
        public ValueTask<bool> TryRegisterAsync(
            string scope, string nonce, DateTimeOffset expiresAt, CancellationToken cancellationToken)
            => throw new InvalidOperationException("redis-secret-detail");
    }

    private sealed class HangingStore : IClaimReplayStore
    {
        public async ValueTask<bool> TryRegisterAsync(
            string scope, string nonce, DateTimeOffset expiresAt, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return true;
        }
    }
}

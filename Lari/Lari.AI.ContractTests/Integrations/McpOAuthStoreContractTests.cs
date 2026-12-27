using Lari.AI.Core.Integrations.OAuth;
using Xunit;

namespace Lari.AI.ContractTests.Integrations;

/// <summary>
/// Behavioral contract every <see cref="IMcpOAuthStore"/> must satisfy: lossless round trip of a connection and an attempt,
/// tenant isolation of every lookup, one pending attempt per tenant, server and subject (a second start wins), an attempt that is consumed
/// exactly once even when several callers race for it, and cleanup by server and by expiry. Each test uses fresh random tenants.
/// </summary>
public abstract class McpOAuthStoreContractTests : IAsyncLifetime
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private IMcpOAuthStore? _store;

    protected abstract Task<IMcpOAuthStore?> CreateStoreAsync();

    protected virtual ValueTask DisposeStoreAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _store = await CreateStoreAsync();

    public ValueTask DisposeAsync() => DisposeStoreAsync();

    [Fact]
    public async Task ARegistrationIsClaimedOncePerServerUntilItsSpacingHasPassed()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var serverId = Guid.NewGuid();
        var spacing = TimeSpan.FromMinutes(1);
        var ct = TestContext.Current.CancellationToken;

        var claims = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => Task.Run(async () => await store.TryClaimRegistrationAsync(tenant, serverId, T0, spacing, ct), ct)));

        Assert.Single(claims, claimed => claimed);
        Assert.False(await store.TryClaimRegistrationAsync(tenant, serverId, T0.AddSeconds(59), spacing, ct));
        Assert.True(await store.TryClaimRegistrationAsync(tenant, Guid.NewGuid(), T0, spacing, ct));
        Assert.True(await store.TryClaimRegistrationAsync(NewTenant(), serverId, T0, spacing, ct));
        Assert.True(await store.TryClaimRegistrationAsync(tenant, serverId, T0.AddMinutes(1), spacing, ct));
    }

    [Fact]
    public async Task Connection_RoundTripsEveryField()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var serverId = Guid.NewGuid();
        var connection = NewConnection(tenant, serverId) with { Status = McpOAuthConnectionStatus.NeedsAuthorization };

        await store.UpsertConnectionAsync(connection, TestContext.Current.CancellationToken);
        var loaded = await store.GetConnectionAsync(tenant, serverId, tenant, TestContext.Current.CancellationToken);

        Assert.NotNull(loaded);
        Assert.Equal(connection.ConnectionId, loaded!.ConnectionId);
        Assert.Equal(McpOAuthConnectionStatus.NeedsAuthorization, loaded.Status);
        Assert.Equal("https://auth.example.test", loaded.Issuer);
        Assert.Equal("https://mcp.example.test/mcp", loaded.ResourceUri);
        Assert.Equal("https://auth.example.test/token", loaded.TokenEndpoint);
        Assert.Equal("https://auth.example.test/revoke", loaded.RevocationEndpoint);
        Assert.Equal("client-1", loaded.ClientId);
        Assert.Equal(McpOAuthClientRegistration.Dynamic, loaded.Registration);
        Assert.Equal("client_secret_post", loaded.TokenAuthMethod);
        Assert.Equal(["a", "b"], loaded.GrantedScopes);
        Assert.Equal(["c"], loaded.RequiredScopes);
        Assert.True(loaded.HasRefreshToken);
        Assert.Equal(T0.AddHours(1), loaded.AccessTokenExpiresAt);
        Assert.Equal("admin-1", loaded.ConnectedBy);
        Assert.Equal("mcp-oauth/key", loaded.TokenSecretKey);
        Assert.Equal("https://auth.example.test/register/client-1", loaded.RegistrationClientUri);
    }

    [Fact]
    public async Task Connection_IsReplacedByAnUpsert_AndListedPerTenantOnly()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var other = NewTenant();
        var serverId = Guid.NewGuid();
        var ct = TestContext.Current.CancellationToken;

        await store.UpsertConnectionAsync(NewConnection(tenant, serverId), ct);
        await store.UpsertConnectionAsync(NewConnection(tenant, serverId) with { Status = McpOAuthConnectionStatus.Failed, ConnectionId = Guid.NewGuid() }, ct);
        await store.UpsertConnectionAsync(NewConnection(other, serverId), ct);

        var mine = await store.ListConnectionsAsync(tenant, ct);
        Assert.Single(mine);
        Assert.Equal(McpOAuthConnectionStatus.Failed, mine[0].Status);
        Assert.Null(await store.GetConnectionAsync(other, Guid.NewGuid(), other, ct));
        Assert.Null(await store.GetConnectionAsync(tenant, serverId, "another-subject", ct));
    }

    [Fact]
    public async Task Connection_DoesNotLeakAcrossTenants()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var other = NewTenant();
        var serverId = Guid.NewGuid();
        var ct = TestContext.Current.CancellationToken;
        await store.UpsertConnectionAsync(NewConnection(tenant, serverId), ct);

        Assert.Null(await store.GetConnectionAsync(other, serverId, tenant, ct));
        Assert.False(await store.DeleteConnectionAsync(other, serverId, tenant, ct));
        Assert.Empty(await store.ListConnectionsAsync(other, ct));
        Assert.NotNull(await store.GetConnectionAsync(tenant, serverId, tenant, ct));
        Assert.True(await store.DeleteConnectionAsync(tenant, serverId, tenant, ct));
        Assert.Null(await store.GetConnectionAsync(tenant, serverId, tenant, ct));
    }

    [Fact]
    public async Task Attempt_RoundTripsEveryField_AndIsTakenOnce()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var attempt = NewAttempt(tenant, Guid.NewGuid(), "hash-1");
        var ct = TestContext.Current.CancellationToken;
        await store.SaveAttemptAsync(attempt, ct);

        var taken = await store.TakeAttemptAsync(tenant, "hash-1", ct);

        Assert.NotNull(taken);
        Assert.Equal(attempt.AttemptId, taken!.AttemptId);
        Assert.Equal(attempt.ServerId, taken.ServerId);
        Assert.Equal("user-1", taken.UserId);
        Assert.Equal("cipher", taken.EncryptedVerifier);
        Assert.Equal("iv", taken.VerifierIv);
        Assert.Equal("https://console.example.test/oauth/mcp/callback", taken.RedirectUri);
        Assert.Equal("client-1", taken.ClientId);
        Assert.Equal(McpOAuthClientRegistration.PreRegistered, taken.Registration);
        Assert.Equal(["a", "b"], taken.Scopes);
        Assert.True(taken.IssuerParameterRequired);
        Assert.Equal(T0.AddMinutes(10), taken.ExpiresAt);
        Assert.Null(await store.TakeAttemptAsync(tenant, "hash-1", ct));
    }

    [Fact]
    public async Task Attempt_CannotBeTakenByAnotherTenant()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var ct = TestContext.Current.CancellationToken;
        await store.SaveAttemptAsync(NewAttempt(tenant, Guid.NewGuid(), "hash-x"), ct);

        Assert.Null(await store.TakeAttemptAsync(NewTenant(), "hash-x", ct));
        Assert.NotNull(await store.TakeAttemptAsync(tenant, "hash-x", ct));
    }

    [Fact]
    public async Task ASecondAttemptForTheSameServer_ReplacesTheFirst()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var serverId = Guid.NewGuid();
        var ct = TestContext.Current.CancellationToken;
        await store.SaveAttemptAsync(NewAttempt(tenant, serverId, "first"), ct);
        await store.SaveAttemptAsync(NewAttempt(tenant, serverId, "second"), ct);

        Assert.Null(await store.TakeAttemptAsync(tenant, "first", ct));
        Assert.NotNull(await store.TakeAttemptAsync(tenant, "second", ct));
    }

    [Fact]
    public async Task AttemptsOfDifferentUsersForTheSameServer_DoNotReplaceEachOther()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var serverId = Guid.NewGuid();
        var ct = TestContext.Current.CancellationToken;

        await store.SaveAttemptAsync(NewAttempt(tenant, serverId, "alice-1") with { Subject = "user-a" }, ct);
        await store.SaveAttemptAsync(NewAttempt(tenant, serverId, "bob") with { Subject = "user-b" }, ct);
        await store.SaveAttemptAsync(NewAttempt(tenant, serverId, "alice-2") with { Subject = "user-a" }, ct);

        Assert.Null(await store.TakeAttemptAsync(tenant, "alice-1", ct));
        Assert.Equal("user-b", (await store.TakeAttemptAsync(tenant, "bob", ct))?.Subject);
        Assert.Equal("user-a", (await store.TakeAttemptAsync(tenant, "alice-2", ct))?.Subject);
    }

    [Fact]
    public async Task ConcurrentCallbacks_ConsumeTheAttemptExactlyOnce()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var ct = TestContext.Current.CancellationToken;
        await store.SaveAttemptAsync(NewAttempt(tenant, Guid.NewGuid(), "race"), ct);

        var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(async () => await store.TakeAttemptAsync(tenant, "race", ct))));

        Assert.Single(results, attempt => attempt is not null);
    }

    [Fact]
    public async Task DeleteForServer_RemovesItsConnectionsAndAttempts_AndNothingElse()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var serverId = Guid.NewGuid();
        var keptServer = Guid.NewGuid();
        var ct = TestContext.Current.CancellationToken;
        await store.UpsertConnectionAsync(NewConnection(tenant, serverId), ct);
        await store.UpsertConnectionAsync(NewConnection(tenant, keptServer), ct);
        await store.SaveAttemptAsync(NewAttempt(tenant, serverId, "gone"), ct);
        await store.SaveAttemptAsync(NewAttempt(tenant, keptServer, "kept"), ct);

        Assert.Equal(1, await store.DeleteForServerAsync(tenant, serverId, ct));

        Assert.Null(await store.GetConnectionAsync(tenant, serverId, tenant, ct));
        Assert.Null(await store.TakeAttemptAsync(tenant, "gone", ct));
        Assert.NotNull(await store.GetConnectionAsync(tenant, keptServer, tenant, ct));
        Assert.NotNull(await store.TakeAttemptAsync(tenant, "kept", ct));
        Assert.Equal(0, await store.DeleteForServerAsync(NewTenant(), serverId, ct));
    }

    [Fact]
    public async Task DeleteExpiredAttempts_RemovesOnlyTheExpiredOnes()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var ct = TestContext.Current.CancellationToken;
        await store.SaveAttemptAsync(NewAttempt(tenant, Guid.NewGuid(), "old") with { ExpiresAt = T0.AddMinutes(-5) }, ct);
        await store.SaveAttemptAsync(NewAttempt(tenant, Guid.NewGuid(), "fresh") with { ExpiresAt = T0.AddMinutes(30) }, ct);

        Assert.True(await store.DeleteExpiredAttemptsAsync(T0, ct) >= 1);

        Assert.Null(await store.TakeAttemptAsync(tenant, "old", ct));
        Assert.NotNull(await store.TakeAttemptAsync(tenant, "fresh", ct));
    }

    private IMcpOAuthStore RequireStore()
    {
        Assert.SkipWhen(_store is null, "The store of this contract run is not available.");
        return _store!;
    }

    private static string NewTenant() => "tenant-" + Guid.NewGuid().ToString("N");

    private static McpOAuthConnection NewConnection(string tenant, Guid serverId)
        => new(tenant, serverId, tenant, Guid.NewGuid(), McpOAuthConnectionStatus.Connected, T0)
        {
            Issuer = "https://auth.example.test",
            ResourceUri = "https://mcp.example.test/mcp",
            TokenEndpoint = "https://auth.example.test/token",
            RevocationEndpoint = "https://auth.example.test/revoke",
            ClientId = "client-1",
            Registration = McpOAuthClientRegistration.Dynamic,
            ClientSecretKey = "mcp-oauth-client/key",
            TokenAuthMethod = "client_secret_post",
            RegisteredRedirectUri = "https://console.example.test/oauth/mcp/callback",
            GrantedScopes = ["a", "b"],
            RequiredScopes = ["c"],
            HasRefreshToken = true,
            AccessTokenExpiresAt = T0.AddHours(1),
            ConnectedAt = T0,
            ConnectedBy = "admin-1",
            LastRefreshAt = T0,
            LastError = null,
            TokenSecretKey = "mcp-oauth/key",
            RegistrationClientUri = "https://auth.example.test/register/client-1"
        };

    private static McpOAuthAttempt NewAttempt(string tenant, Guid serverId, string stateHash)
        => new(
            stateHash,
            tenant,
            serverId,
            "user-1",
            "cipher",
            "iv",
            "https://console.example.test/oauth/mcp/callback",
            "https://auth.example.test",
            "https://auth.example.test/token",
            "https://mcp.example.test/mcp",
            "client-1",
            McpOAuthClientRegistration.PreRegistered,
            T0,
            T0.AddMinutes(10))
        {
            AttemptId = Guid.NewGuid(),
            Scopes = ["a", "b"],
            IssuerParameterRequired = true
        };
}

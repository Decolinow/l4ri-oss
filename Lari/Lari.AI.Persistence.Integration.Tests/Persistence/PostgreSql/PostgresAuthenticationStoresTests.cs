using Lari.AI.Core.Identity.Authentication;
using Lari.AI.Persistence.PostgreSql.Identity;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Sign-in codes and authentication sessions on PostgreSQL: single use, expiry, revocation scope.</summary>
public sealed class PostgresAuthenticationStoresTests : IAsyncLifetime
{
    private NpgsqlDataSource? _dataSource;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();

    public async ValueTask DisposeAsync()
    {
        if (_dataSource is null) return;
        await using var connection = await _dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("DROP TABLE IF EXISTS lari_external_sign_in_codes, lari_authentication_sessions", connection);
        await command.ExecuteNonQueryAsync();
        await _dataSource.DisposeAsync();
    }

    [Fact]
    public async Task SignInCode_IsSingleUseEvenUnderConcurrentRedemption()
    {
        if (_dataSource is null) return;
        var store = new PostgresExternalSignInCodeStore(_dataSource);
        await store.SetAsync(new ExternalSignInCode("h1", "t", "u", DateTimeOffset.UtcNow.AddMinutes(5)), Ct);

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => store.RedeemAsync("h1", Ct).AsTask()));
        Assert.Single(results, r => r is not null);
        Assert.Equal("u", results.Single(r => r is not null)!.UserId);
        Assert.Null(await store.RedeemAsync("h1", Ct));
    }

    [Fact]
    public async Task SignInCode_ExpiredOrUnknownCodesAreNotRedeemable()
    {
        if (_dataSource is null) return;
        var store = new PostgresExternalSignInCodeStore(_dataSource);
        await store.SetAsync(new ExternalSignInCode("old", "t", "u", DateTimeOffset.UtcNow.AddMinutes(-1)), Ct);
        Assert.Null(await store.RedeemAsync("old", Ct));
        Assert.Null(await store.RedeemAsync("never", Ct));
    }

    [Fact]
    public async Task Sessions_ExpireAndAreRevokedIndividuallyOrPerUserTenant()
    {
        if (_dataSource is null) return;
        var store = new PostgresAuthenticationSessionStore(_dataSource);
        var now = DateTimeOffset.UtcNow;
        AuthenticationSession Session(string hash, string user, string tenant, int minutes) =>
            new(hash, user, tenant, now, now.AddMinutes(minutes));
        await store.SetAsync(Session("a1", "u1", "t1", 10), Ct);
        await store.SetAsync(Session("a2", "u1", "t1", 10), Ct);
        await store.SetAsync(Session("b1", "u1", "t2", 10), Ct);
        await store.SetAsync(Session("dead", "u1", "t1", -1), Ct);

        Assert.Null(await store.GetAsync("dead", Ct));
        Assert.Equal("u1", (await store.GetAsync("a1", Ct))!.UserId);

        await store.RevokeAsync("a1", Ct);
        Assert.Null(await store.GetAsync("a1", Ct));
        Assert.NotNull(await store.GetAsync("a2", Ct));

        await store.RevokeForUserTenantAsync("u1", "t1", Ct);
        Assert.Null(await store.GetAsync("a2", Ct));
        Assert.NotNull(await store.GetAsync("b1", Ct));
    }
}

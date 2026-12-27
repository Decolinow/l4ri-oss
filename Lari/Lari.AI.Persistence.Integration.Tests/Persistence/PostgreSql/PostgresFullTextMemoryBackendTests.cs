using Lari.AI.Core.Memory.Domain;
using Lari.AI.Persistence.PostgreSql.Memory;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Full-text memory on PostgreSQL: relevance ranking, any-term matching, (tenant, user) isolation, session filter, deletion scope.</summary>
[Collection("PostgreSQL memory tables")]
public sealed class PostgresFullTextMemoryBackendTests : IAsyncLifetime
{
    private NpgsqlDataSource? _dataSource;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public async ValueTask InitializeAsync() => _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();

    public async ValueTask DisposeAsync()
    {
        if (_dataSource is null) return;
        await using var connection = await _dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("DROP TABLE IF EXISTS lari_memories", connection);
        await command.ExecuteNonQueryAsync();
        await _dataSource.DisposeAsync();
    }

    private static UserMemory Memory(string id, string content, string tenant = "t", string user = "u", string session = "s1") =>
        new(id, content, tenant, user, session, "run", "fact", 3, "why", T0);

    [Fact]
    public async Task Search_MatchesAnyTermRanksByRelevanceAndSurvivesHostileQueries()
    {
        if (_dataSource is null) return;
        var backend = new PostgresFullTextMemoryBackend(_dataSource);
        await backend.SaveAsync(Memory("m1", "the user prefers dark roast coffee in the morning"), Ct);
        await backend.SaveAsync(Memory("m2", "coffee"), Ct);
        await backend.SaveAsync(Memory("m3", "likes hiking on weekends"), Ct);

        var results = await backend.SearchAsync("t", "u", "dark roast coffee", null, 10, Ct);
        Assert.Equal("m1", results[0].Id);
        Assert.Contains(results, r => r.Id == "m2");
        Assert.DoesNotContain(results, r => r.Id == "m3");
        Assert.True(results[0].Score > results[^1].Score);

        Assert.Empty(await backend.SearchAsync("t", "u", "   ", null, 10, Ct));
        Assert.Empty(await backend.SearchAsync("t", "u", "!!! ' | & ( ) :*", null, 10, Ct));
        Assert.Single(await backend.SearchAsync("t", "u", "hiking'; DROP TABLE lari_memories; --", null, 10, Ct));
        Assert.Single(await backend.SearchAsync("t", "u", "coffee hiking", null, 1, Ct));
    }

    [Fact]
    public async Task Search_ScoreIsTheNormalisedRankNotThePosition()
    {
        if (_dataSource is null) return;
        var backend = new PostgresFullTextMemoryBackend(_dataSource);
        await backend.SaveAsync(Memory("m1", "alpha beta gamma"), Ct);
        await backend.SaveAsync(Memory("m2", "alpha"), Ct);
        for (var i = 0; i < 30; i++)
        {
            await backend.SaveAsync(Memory($"filler{i}", $"filler{i} words"), Ct);
        }

        var results = await backend.SearchAsync("t", "u", "alpha beta gamma", null, 10, Ct);

        Assert.Equal(2, results.Count);
        Assert.All(results, r => Assert.InRange(r.Score, double.Epsilon, 0.999999));
        Assert.True(results[0].Score > results[1].Score);
        Assert.NotEqual(0.99, results[1].Score, 6);
    }

    [Fact]
    public async Task Search_NeverCrossesTenantOrUserAndCanScopeToASession()
    {
        if (_dataSource is null) return;
        var backend = new PostgresFullTextMemoryBackend(_dataSource);
        await backend.SaveAsync(Memory("own", "secret plan", session: "s1"), Ct);
        await backend.SaveAsync(Memory("own2", "secret plan again", session: "s2"), Ct);
        await backend.SaveAsync(Memory("other-user", "secret plan", user: "v"), Ct);
        await backend.SaveAsync(Memory("other-tenant", "secret plan", tenant: "x"), Ct);

        Assert.Equal(["own", "own2"], (await backend.SearchAsync("t", "u", "secret", null, 10, Ct)).Select(r => r.Id).Order());
        Assert.Equal(["own2"], (await backend.SearchAsync("t", "u", "secret", "s2", 10, Ct)).Select(r => r.Id));
    }

    [Fact]
    public async Task ListExpired_ReturnsOnlyTheTenantsMemoriesOlderThanTheCutoff()
    {
        if (_dataSource is null) return;
        var backend = new PostgresFullTextMemoryBackend(_dataSource);
        await backend.SaveAsync(Memory("old", "alpha old") with { CreatedAt = T0 }, Ct);
        await backend.SaveAsync(Memory("fresh", "alpha fresh") with { CreatedAt = T0.AddDays(2) }, Ct);
        await backend.SaveAsync(Memory("foreign", "alpha", tenant: "other") with { CreatedAt = T0 }, Ct);

        var expired = await backend.ListExpiredAsync("t", T0.AddDays(1), 100, Ct);

        Assert.Equal([new ExpiredMemoryRef("t", "u", "old")], expired);
    }

    [Fact]
    public async Task ListExpired_HonoursTheLimitAndListsTheOldestFirst()
    {
        if (_dataSource is null) return;
        var backend = new PostgresFullTextMemoryBackend(_dataSource);
        await backend.SaveAsync(Memory("second", "alpha second") with { CreatedAt = T0.AddHours(2) }, Ct);
        await backend.SaveAsync(Memory("first", "alpha first") with { CreatedAt = T0.AddHours(1) }, Ct);
        await backend.SaveAsync(Memory("third", "alpha third") with { CreatedAt = T0.AddHours(3) }, Ct);

        var expired = await backend.ListExpiredAsync("t", T0.AddDays(1), 2, Ct);

        Assert.Equal(["first", "second"], expired.Select(entry => entry.MemoryId));
    }

    [Fact]
    public async Task ListExpired_SeesRowsWrittenBeforeTheColumnExisted()
    {
        if (_dataSource is null) return;
        var first = new PostgresFullTextMemoryBackend(_dataSource);
        await first.SaveAsync(Memory("warmup", "alpha") with { CreatedAt = T0.AddDays(5) }, Ct);
        await using (var connection = await _dataSource.OpenConnectionAsync(Ct))
        {
            await using var drop = new NpgsqlCommand("ALTER TABLE lari_memories DROP COLUMN created_at", connection);
            await drop.ExecuteNonQueryAsync(Ct);
            var old = Memory("legacy", "alpha") with { CreatedAt = T0 };
            await using var insert = new NpgsqlCommand(
                "INSERT INTO lari_memories (id, tenant_id, user_id, session_id, content, data) VALUES (@id, @tenant, @user, @session, @content, @data)",
                connection);
            insert.Parameters.AddWithValue("id", old.Id);
            insert.Parameters.AddWithValue("tenant", old.TenantId);
            insert.Parameters.AddWithValue("user", old.UserId);
            insert.Parameters.AddWithValue("session", old.SessionId);
            insert.Parameters.AddWithValue("content", old.Content);
            insert.Parameters.Add(new NpgsqlParameter("data", NpgsqlTypes.NpgsqlDbType.Jsonb) { Value = System.Text.Json.JsonSerializer.Serialize(old) });
            await insert.ExecuteNonQueryAsync(Ct);
        }

        // A new instance runs the schema batch again, as the first start after an upgrade does.
        var restarted = new PostgresFullTextMemoryBackend(_dataSource);
        var expired = await restarted.ListExpiredAsync("t", T0.AddDays(1), 100, Ct);

        Assert.Equal(["legacy"], expired.Select(entry => entry.MemoryId));
    }

    [Fact]
    public async Task Save_UpsertsByIdAndDeleteIsScopedToTheOwner()
    {
        if (_dataSource is null) return;
        var backend = new PostgresFullTextMemoryBackend(_dataSource);
        await backend.SaveAsync(Memory("m", "alpha"), Ct);
        await backend.SaveAsync(Memory("m", "beta"), Ct);
        Assert.Empty(await backend.SearchAsync("t", "u", "alpha", null, 10, Ct));
        Assert.Single(await backend.SearchAsync("t", "u", "beta", null, 10, Ct));

        Assert.False(await backend.DeleteAsync("t", "other", "m", Ct));
        Assert.False(await backend.DeleteAsync("x", "u", "m", Ct));
        Assert.True(await backend.DeleteAsync("t", "u", "m", Ct));
        Assert.False(await backend.DeleteAsync("t", "u", "m", Ct));
    }
}

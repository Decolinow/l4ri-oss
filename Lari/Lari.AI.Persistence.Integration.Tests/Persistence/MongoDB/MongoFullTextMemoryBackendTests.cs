using Lari.AI.Core.Memory.Domain;
using Lari.AI.Persistence.MongoDB.Memory;
using MongoDB.Driver;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Full-text memory on MongoDB: the score is the normalised text score, and a search never crosses (tenant, user).</summary>
public sealed class MongoFullTextMemoryBackendTests : IAsyncLifetime
{
    private IMongoDatabase? _database;
    private MongoFullTextMemoryBackend? _backend;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public async ValueTask InitializeAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_memory_fulltext"));
        if (_database is null)
        {
            return;
        }

        var backend = new MongoFullTextMemoryBackend(_database);
        if (await IntegrationInfrastructure.TryRunMongoMigrationAsync(() => backend.MigrateAsync(CancellationToken.None)))
        {
            _backend = backend;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_database is not null)
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(_database);
        }
    }

    private static UserMemory Memory(string id, string content, string tenant = "t", string user = "u") =>
        new(id, content, tenant, user, "s1", "run", "fact", 3, "why", T0);

    [Fact]
    public async Task Search_ScoreIsTheNormalisedTextScoreNotThePosition()
    {
        if (_backend is null) return;
        await _backend.SaveAsync(Memory("m1", "alpha beta gamma"), Ct);
        await _backend.SaveAsync(Memory("m2", "alpha"), Ct);
        for (var i = 0; i < 30; i++)
        {
            await _backend.SaveAsync(Memory($"filler{i}", $"filler{i} words"), Ct);
        }

        var results = await _backend.SearchAsync("t", "u", "alpha beta gamma", null, 10, Ct);

        Assert.Equal(2, results.Count);
        Assert.All(results, r => Assert.InRange(r.Score, double.Epsilon, 0.999999));
        Assert.True(results[0].Score > results[1].Score);
        Assert.NotEqual(0.99, results[1].Score, 6);
    }

    [Fact]
    public async Task Search_NeverCrossesTenantOrUser()
    {
        if (_backend is null) return;
        await _backend.SaveAsync(Memory("own", "secret plan"), Ct);
        await _backend.SaveAsync(Memory("other-user", "secret plan", user: "v"), Ct);
        await _backend.SaveAsync(Memory("other-tenant", "secret plan", tenant: "x"), Ct);

        Assert.Equal(["own"], (await _backend.SearchAsync("t", "u", "secret", null, 10, Ct)).Select(r => r.Id));
        Assert.Equal(["other-user"], (await _backend.SearchAsync("t", "v", "secret", null, 10, Ct)).Select(r => r.Id));
        Assert.Equal(["other-tenant"], (await _backend.SearchAsync("x", "u", "secret", null, 10, Ct)).Select(r => r.Id));
    }
}

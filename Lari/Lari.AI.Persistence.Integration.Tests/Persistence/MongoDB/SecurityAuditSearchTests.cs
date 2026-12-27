using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Persistence.MongoDB.Auditing;
using Lari.AI.Persistence.MongoDB.Serialization;
using Lari.AI.Persistence.PostgreSql.Identity;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Searching the security audit trail answers the same in memory, on MongoDB and on PostgreSQL.</summary>
[Collection(PostgresUsageAndChatTables.CollectionName)]
public sealed class SecurityAuditSearchTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task InMemory_SearchesTheWholeTrail() => await AssertSearchAsync(new InMemorySecurityAuditStore());

    [Fact]
    public async Task MongoDb_SearchesTheWholeTrail()
    {
        LariMongoSerialization.Configure();
        var database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(IntegrationInfrastructure.UniqueDatabaseName("audit_search"));
        if (database is null) Assert.Skip($"MongoDB at {IntegrationInfrastructure.MongoEndpointForDiagnostics} is not reachable.");
        try
        {
            await AssertSearchAsync(new MongoSecurityAuditStore(database));
        }
        finally
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(database, cancellationToken: Ct);
        }
    }

    [Fact]
    public async Task PostgreSql_SearchesTheWholeTrail()
    {
        await using var dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();
        if (dataSource is null) return;
        await AssertSearchAsync(new PostgresSecurityAuditStore(dataSource));
    }

    [Fact]
    public async Task InMemory_KeepsAndForgetsTheActorName() => await AssertActorNameAsync(new InMemorySecurityAuditStore());

    [Fact]
    public async Task MongoDb_KeepsAndForgetsTheActorName()
    {
        LariMongoSerialization.Configure();
        var database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(IntegrationInfrastructure.UniqueDatabaseName("audit_names"));
        if (database is null) Assert.Skip($"MongoDB at {IntegrationInfrastructure.MongoEndpointForDiagnostics} is not reachable.");
        try
        {
            await AssertActorNameAsync(new MongoSecurityAuditStore(database));
        }
        finally
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(database, cancellationToken: Ct);
        }
    }

    [Fact]
    public async Task PostgreSql_KeepsAndForgetsTheActorName()
    {
        await using var dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();
        if (dataSource is null) return;
        await AssertActorNameAsync(new PostgresSecurityAuditStore(dataSource));
    }

    private static async Task AssertActorNameAsync(ISecurityAuditStore store)
    {
        var tenant = $"audit-{Guid.NewGuid():N}";
        foreach (var user in new[] { "u1", "u2" })
        {
            await store.RecordAsync(
                new(Guid.NewGuid(), tenant, user, "", SecurityAuditAction.LoginSucceeded, "", DateTimeOffset.UtcNow) { ActorName = user + " name" }, Ct);
        }

        Assert.Equal(1, await store.ForgetActorNameAsync(tenant, "u1", Ct));
        var rows = await store.ListAsync(tenant, null, 10, Ct);
        Assert.Null(rows.Single(row => row.UserId == "u1").ActorName);
        Assert.Equal("u2 name", rows.Single(row => row.UserId == "u2").ActorName);
    }

    private static async Task AssertSearchAsync(ISecurityAuditStore store)
    {
        var tenant = $"audit-{Guid.NewGuid():N}";
        var start = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        SecurityAuditEntry Entry(int day, SecurityAuditAction action, string identifier, string detail, string? user = "u1", string? of = null)
            => new(Guid.NewGuid(), of ?? tenant, user, identifier, action, detail, start.AddDays(day));

        var old = Entry(0, SecurityAuditAction.TenantSuspended, "acme", "billing 100% hold");
        var failed = Entry(1, SecurityAuditAction.LoginFailed, "Ana@Example.com", "wrong password", "u2");
        await store.RecordAsync(old, Ct);
        await store.RecordAsync(failed, Ct);
        for (var day = 2; day < 8; day++) await store.RecordAsync(Entry(day, SecurityAuditAction.LoginSucceeded, "bob", "signed in"), Ct);
        await store.RecordAsync(Entry(0, SecurityAuditAction.TenantSuspended, "acme", "billing", of: tenant + "-other"), Ct);

        async Task<Guid[]> Find(SecurityAuditFilter filter)
        {
            var page = await store.SearchPageAsync(tenant, filter, null, 100, Ct);
            Assert.Equal((long)page.Count, await store.CountMatchingAsync(tenant, filter, Ct));
            return page.Select(entry => entry.Id).ToArray();
        }

        // An old event is found by its day, its kind, its text and its label, however many newer events there are.
        Assert.Equal([old.Id], await Find(new() { Before = start.AddDays(1) }));
        Assert.Equal([failed.Id], await Find(new() { From = start.AddDays(1), Before = start.AddDays(2) }));
        Assert.Equal([old.Id], await Find(new() { Action = SecurityAuditAction.TenantSuspended, ExcludeSignIns = true }));
        Assert.Equal([failed.Id, old.Id], await Find(new() { ExcludeSignIns = true }));
        Assert.Equal([failed.Id], await Find(new() { Text = "ana@example" }));
        Assert.Equal([old.Id], await Find(new() { Text = "100%" }));
        Assert.Empty(await Find(new() { Text = "%password" }));
        Assert.Equal([old.Id], await Find(new() { Text = "suspenso", TextActions = [SecurityAuditAction.TenantSuspended] }));
        Assert.Equal([failed.Id], await Find(new() { UserId = "u2", ExcludeSignIns = true }));

        // An accepted two-step code is part of signing in; a wrong one stays.
        var code = Entry(8, SecurityAuditAction.MfaChallengeSucceeded, "eve", "code accepted");
        await store.RecordAsync(code, Ct);
        Assert.DoesNotContain(code.Id, await Find(new() { ExcludeSignIns = true }));
        Assert.Equal([code.Id], await Find(new() { Action = SecurityAuditAction.MfaChallengeSucceeded, ExcludeSignIns = true }));

        // Address and browser are kept by the store, and the address narrows the trail.
        var fromOffice = Entry(9, SecurityAuditAction.LoginFailed, "eve", "wrong password") with { SourceIp = "203.0.113.7", UserAgent = "TESTE/1" };
        await store.RecordAsync(fromOffice, Ct);
        var kept = Assert.Single(await store.SearchPageAsync(tenant, new() { SourceIp = "203.0.113.7" }, null, 100, Ct));
        Assert.Equal(("203.0.113.7", "TESTE/1"), (kept.SourceIp, kept.UserAgent));
        Assert.Empty(await Find(new() { SourceIp = "203.0.113.8" }));

        // The cursor continues a search.
        var first = await store.SearchPageAsync(tenant, new() { ExcludeSignIns = true }, null, 1, Ct);
        var second = await store.SearchPageAsync(tenant, new() { ExcludeSignIns = true }, new UsagePageCursor(first[0].Timestamp, first[0].Id), 1, Ct);
        Assert.Equal(failed.Id, Assert.Single(second).Id);
    }
}

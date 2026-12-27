using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Secrets.Domain;
using Lari.AI.Persistence.PostgreSql.Billing;
using Lari.AI.Persistence.PostgreSql.Identity;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Usage ledgers, pricing overrides, audit trail and secrets on PostgreSQL: filters, ordering, tenant isolation, idempotence.</summary>
[Collection(PostgresUsageAndChatTables.CollectionName)]
public sealed class PostgresBillingAndSecurityStoresTests : IAsyncLifetime
{
    private NpgsqlDataSource? _dataSource;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public async ValueTask InitializeAsync() => _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();

    public async ValueTask DisposeAsync()
    {
        if (_dataSource is null) return;
        await using var connection = await _dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            "DROP TABLE IF EXISTS lari_embedding_usage, lari_generation_usage, lari_embedding_pricing_overrides, lari_security_audit_log, lari_secrets", connection);
        await command.ExecuteNonQueryAsync();
        await _dataSource.DisposeAsync();
    }

    [Fact]
    public async Task GenerationUsage_FiltersByTenantUserProviderAndWindowInTimeOrder()
    {
        if (_dataSource is null) return;
        var store = new PostgresGenerationUsageStore(_dataSource);
        GenerationUsageRecord Rec(string tenant, string user, string provider, int minutes) =>
            new(Guid.NewGuid(), tenant, new GenerationUsageLineItem("image", provider, 1, 0.1m, 0.1m), user, null, T0.AddMinutes(minutes));
        await store.RecordAsync(Rec("a", "u1", "p1", 3), Ct);
        await store.RecordAsync(Rec("a", "u1", "p2", 1), Ct);
        await store.RecordAsync(Rec("a", "u2", "p1", 2), Ct);
        await store.RecordAsync(Rec("b", "u1", "p1", 0), Ct);

        var all = await store.ListAsync("a", cancellationToken: Ct);
        Assert.Equal(3, all.Count);
        Assert.Equal(all.OrderBy(r => r.Timestamp).Select(r => r.Id), all.Select(r => r.Id));
        Assert.Equal(2, (await store.ListAsync("a", providerName: "p1", cancellationToken: Ct)).Count);
        Assert.Equal(2, (await store.ListAsync("a", userId: "u1", cancellationToken: Ct)).Count);
        Assert.Single(await store.ListAsync("a", since: T0.AddMinutes(2), until: T0.AddMinutes(2), cancellationToken: Ct));
        Assert.Single(await store.ListAsync("a", limit: 1, cancellationToken: Ct));
        Assert.Single(await store.ListAsync("b", cancellationToken: Ct));
    }

    [Fact]
    public async Task EmbeddingUsage_FiltersByTenantUserAgentAndWindow()
    {
        if (_dataSource is null) return;
        var store = new PostgresEmbeddingUsageStore(_dataSource);
        EmbeddingUsageRecord Rec(string tenant, string user, string agent, int minutes) =>
            new(Guid.NewGuid(), tenant, EmbeddingUsagePurpose.MemorySearch, 10, user, null, null, agent, null, "m", 0.01m, "USD", T0.AddMinutes(minutes), null, 10, 0, 0, 0);
        await store.RecordAsync(Rec("a", "u1", "ag1", 1), Ct);
        await store.RecordAsync(Rec("a", "u2", "ag2", 2), Ct);
        await store.RecordAsync(Rec("b", "u1", "ag1", 3), Ct);

        Assert.Equal(2, (await store.ListAsync("a", cancellationToken: Ct)).Count);
        Assert.Single(await store.ListAsync("a", agentId: "ag2", cancellationToken: Ct));
        Assert.Single(await store.ListAsync("a", userId: "u1", cancellationToken: Ct));
        Assert.Single(await store.ListAsync("a", since: T0.AddMinutes(2), cancellationToken: Ct));
        Assert.Single(await store.ListAsync("b", cancellationToken: Ct));
    }

    [Fact]
    public async Task PricingOverrides_SeedOnceKeepAdminEditsAndRejectDuplicateModels()
    {
        if (_dataSource is null) return;
        var seed = new EmbeddingPricingOverride(Guid.NewGuid(), "OpenAI", "text-embedding-3-small", 0.02m, "USD", T0, "config");
        var store = new PostgresEmbeddingPricingOverrideStore(_dataSource, [seed]);
        Assert.Single(await store.ListAsync(Ct));

        await store.UpsertAsync(seed with { PricePer1M = 0.5m, UpdatedBy = "admin" }, Ct);
        var restarted = new PostgresEmbeddingPricingOverrideStore(_dataSource, [seed]);
        Assert.Equal(0.5m, (await restarted.GetAsync(seed.Id, Ct))!.PricePer1M);

        await Assert.ThrowsAsync<PostgresException>(async () =>
            await restarted.UpsertAsync(seed with { Id = Guid.NewGuid(), Provider = "openai", ModelName = "TEXT-EMBEDDING-3-SMALL" }, Ct));

        Assert.True(await restarted.DeleteAsync(seed.Id, Ct));
        Assert.False(await restarted.DeleteAsync(seed.Id, Ct));
        Assert.Null(await restarted.GetAsync(seed.Id, Ct));
    }

    [Fact]
    public async Task SecurityAudit_ListsNewestFirstScopedByTenantAndUser()
    {
        if (_dataSource is null) return;
        var store = new PostgresSecurityAuditStore(_dataSource);
        SecurityAuditEntry Entry(string tenant, string? user, int minutes) =>
            new(Guid.NewGuid(), tenant, user, "id", SecurityAuditAction.LoginSucceeded, "detail", T0.AddMinutes(minutes));
        await store.RecordAsync(Entry("a", "u1", 1), Ct);
        await store.RecordAsync(Entry("a", "u2", 3), Ct);
        await store.RecordAsync(Entry("a", "u1", 2), Ct);
        await store.RecordAsync(Entry("b", "u1", 9), Ct);

        var all = await store.ListAsync("a", null, 10, Ct);
        Assert.Equal([T0.AddMinutes(3), T0.AddMinutes(2), T0.AddMinutes(1)], all.Select(e => e.Timestamp));
        Assert.Equal(2, (await store.ListAsync("a", "u1", 10, Ct)).Count);
        Assert.Single(await store.ListAsync("a", null, 0, Ct));
        Assert.Single(await store.ListAsync("b", null, 10, Ct));
    }

    [Fact]
    public async Task SecurityAudit_CountsAndPagesScopedByTenantAndUser()
    {
        if (_dataSource is null) return;
        var store = new PostgresSecurityAuditStore(_dataSource);
        SecurityAuditEntry Entry(string tenant, string user, int minutes) =>
            new(Guid.NewGuid(), tenant, user, "id", SecurityAuditAction.LoginSucceeded, "detail", T0.AddMinutes(minutes).AddTicks(7));
        // Two entries share an instant, so a page boundary has to be settled by the id.
        foreach (var entry in new[] { Entry("c", "u1", 1), Entry("c", "u1", 2), Entry("c", "u2", 2), Entry("c", "u1", 3), Entry("d", "u1", 4) })
        {
            await store.RecordAsync(entry, Ct);
        }

        Assert.Equal(4, await store.CountAsync("c", null, Ct));
        Assert.Equal(3, await store.CountAsync("c", "u1", Ct));
        Assert.Equal(0, await store.CountAsync("missing", null, Ct));

        var seen = new List<SecurityAuditEntry>();
        UsagePageCursor? after = null;
        for (var page = 0; page < 10; page++)
        {
            var entries = await store.ListPageAsync("c", null, after, 2, Ct);
            if (entries.Count == 0) break;
            seen.AddRange(entries);
            after = new UsagePageCursor(entries[^1].Timestamp, entries[^1].Id);
        }

        Assert.Equal(4, seen.Count);
        Assert.Equal(4, seen.Select(e => e.Id).Distinct().Count());
        Assert.Equal(seen.OrderByDescending(e => e.Timestamp).Select(e => e.Timestamp), seen.Select(e => e.Timestamp));
    }

    [Fact]
    public async Task Secrets_UpsertReplacesPerTenantKeyAndNeverLeaksAcrossTenants()
    {
        if (_dataSource is null) return;
        var store = new PostgresSecretStore(_dataSource);
        SecretRecord Rec(string tenant, string key, string value) => new(tenant, key, value, "iv", T0, T0);
        await store.UpsertAsync(Rec("a", "k1", "v1"), Ct);
        await store.UpsertAsync(Rec("a", "k1", "v2"), Ct);
        await store.UpsertAsync(Rec("a", "k0", "x"), Ct);
        await store.UpsertAsync(Rec("b", "k1", "other"), Ct);

        Assert.Equal("v2", (await store.GetAsync("a", "k1", Ct))!.EncryptedValue);
        Assert.Equal(["k0", "k1"], (await store.ListAsync("a", Ct)).Select(s => s.Key));
        Assert.Equal("other", (await store.GetAsync("b", "k1", Ct))!.EncryptedValue);
        Assert.Null(await store.GetAsync("b", "k0", Ct));
        Assert.True(await store.DeleteAsync("a", "k1", Ct));
        Assert.False(await store.DeleteAsync("a", "k1", Ct));
        Assert.NotNull(await store.GetAsync("b", "k1", Ct));
    }
}

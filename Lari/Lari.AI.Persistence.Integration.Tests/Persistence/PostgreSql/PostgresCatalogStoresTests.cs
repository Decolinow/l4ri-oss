using Lari.AI.Core.Placeholders.Domain;
using Lari.AI.Core.Prompts.Domain;
using Lari.AI.Core.Skills.Domain;
using Lari.AI.Persistence.PostgreSql.Catalogs;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>The tenant-aware catalogs on PostgreSQL: shared default, tenant override, merge, isolation, validation, removal.</summary>
public sealed class PostgresCatalogStoresTests : IAsyncLifetime
{
    private NpgsqlDataSource? _dataSource;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _dataSource = await IntegrationInfrastructure.TryConnectPostgresAsync();

    public async ValueTask DisposeAsync()
    {
        if (_dataSource is null) return;
        await using var connection = await _dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("DROP TABLE IF EXISTS lari_prompts, lari_skills, lari_placeholders", connection);
        await command.ExecuteNonQueryAsync();
        await _dataSource.DisposeAsync();
    }

    private static PromptDefinition Prompt(string key, string tenant, string content, string owner = "prompts") =>
        new() { Key = key, TenantId = tenant, Content = content, OwnerModule = owner };

    [Fact]
    public async Task Prompts_TenantEntryOverridesTheSharedOneAndIsInvisibleToOtherTenants()
    {
        if (_dataSource is null) return;
        var store = new PostgresPromptCatalog(_dataSource);
        await store.UpsertAsync(Prompt("greeting", "", "shared"), Ct);
        await store.UpsertAsync(Prompt("greeting", "a", "tenant a"), Ct);
        await store.UpsertAsync(Prompt("only-b", "b", "b only", owner: "other"), Ct);

        Assert.Equal("tenant a", (await store.GetAsync("GREETING ", "a", Ct))!.Content);
        Assert.Equal("shared", (await store.GetAsync("greeting", "b", Ct))!.Content);
        Assert.Null(await store.GetAsync("only-b", "a", Ct));

        var listA = await store.ListAsync("a", cancellationToken: Ct);
        Assert.Equal(["greeting"], listA.Select(p => p.Key));
        Assert.Equal("tenant a", listA.Single().Content);
        Assert.Equal(["greeting", "only-b"], (await store.ListAsync("b", cancellationToken: Ct)).Select(p => p.Key));
        Assert.Equal(["only-b"], (await store.ListAsync("b", "other", Ct)).Select(p => p.Key));
    }

    [Fact]
    public async Task Prompts_UpsertReplacesInPlaceInvalidKeysAreRejectedAndRemovalIsTenantScoped()
    {
        if (_dataSource is null) return;
        var store = new PostgresPromptCatalog(_dataSource);
        await store.UpsertAsync(Prompt("p", "a", "one"), Ct);
        await store.UpsertAsync(Prompt("p", "a", "two"), Ct);
        Assert.Equal("two", (await store.GetAsync("p", "a", Ct))!.Content);
        Assert.Single(await store.ListAsync("a", cancellationToken: Ct));

        await Assert.ThrowsAsync<ArgumentException>(async () => await store.UpsertAsync(Prompt("Bad Key", "a", "x"), Ct));
        Assert.False(await store.RemoveAsync("p", "b", Ct));
        Assert.True(await store.RemoveAsync("P", "a", Ct));
        Assert.Null(await store.GetAsync("p", "a", Ct));
    }

    [Fact]
    public async Task Skills_FollowTheSameSharedAndTenantRules()
    {
        if (_dataSource is null) return;
        var store = new PostgresSkillCatalog(_dataSource);
        SkillDefinition Skill(string tenant, string instructions) => new()
        {
            Key = "summarise", TenantId = tenant, DisplayName = "Summarise", Description = "d", Instructions = instructions
        };
        await store.UpsertAsync(Skill("", "shared"), Ct);
        await store.UpsertAsync(Skill("a", "tenant a"), Ct);

        Assert.Equal("tenant a", (await store.GetAsync("summarise", "a", Ct))!.Instructions);
        Assert.Equal("shared", (await store.GetAsync("summarise", "b", Ct))!.Instructions);
        Assert.True(await store.RemoveAsync("summarise", "a", Ct));
        Assert.Equal("shared", (await store.GetAsync("summarise", "a", Ct))!.Instructions);
    }

    [Fact]
    public async Task Placeholders_AreMatchedExactlyAndMergedPerTenant()
    {
        if (_dataSource is null) return;
        var store = new PostgresPlaceholderRegistry(_dataSource);
        PlaceholderDefinition Placeholder(string tenant, string value) => new() { Name = "company_name", TenantId = tenant, Value = value };
        await store.UpsertAsync(Placeholder("", "Shared Co"), Ct);
        await store.UpsertAsync(Placeholder("a", "A Co"), Ct);

        Assert.Equal("A Co", (await store.GetAsync("company_name", "a", Ct))!.Value);
        Assert.Equal("Shared Co", (await store.GetAsync("company_name", "b", Ct))!.Value);
        Assert.Equal("A Co", Assert.Single(await store.ListAsync("a", Ct)).Value);
        Assert.False(await store.RemoveAsync("company_name", "b", Ct));
        Assert.True(await store.RemoveAsync("company_name", "a", Ct));
    }
}

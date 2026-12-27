using Lari.AI.Core.Memory.Graph;
using Xunit;

namespace Lari.AI.ContractTests;

/// <summary>
/// Behavioral contract every memory graph store must satisfy: a replace is idempotent and swaps the derived edges of the memory, an
/// entity nobody mentions anymore is gone, deleting a memory or a user removes the evidence quotes with it, and a read is bound to
/// the tenant and the user (no node is shared between users or tenants).
/// </summary>
public abstract class MemoryGraphStoreContractTests : IAsyncLifetime
{
    private (IMemoryGraphStore Store, IMemoryGraphRecordSource Records)? _stores;

    protected abstract Task<(IMemoryGraphStore Store, IMemoryGraphRecordSource Records)?> CreateAsync();

    protected virtual ValueTask DisposeStoresAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _stores = await CreateAsync();

    public ValueTask DisposeAsync() => DisposeStoresAsync();

    protected static string NewTenant() => "mg-" + Guid.NewGuid().ToString("N")[..10];

    private static ExtractedEntity Entity(string tenant, string user, string name, string type, string content)
    {
        var start = content.IndexOf(name, StringComparison.Ordinal);
        var key = type + ":" + name.ToLowerInvariant();
        return new ExtractedEntity(
            $"ent_{tenant}_{user}_{name}".Replace(' ', '_'), name, type, key, [],
            new Evidence(name, start, start + name.Length, GroundingKind.Exact), 0.9);
    }

    private static ExtractedRelation Relation(
        string memoryId, string source, string type, ExtractedEntity target, string content, string quote,
        RelationPolarity polarity = RelationPolarity.Affirmed, bool verified = false)
    {
        var start = content.IndexOf(quote, StringComparison.Ordinal);
        return new ExtractedRelation(
            $"rel_{memoryId}_{source}_{type}_{target.Name}_{polarity}".Replace(' ', '_'), source, type, target.Id,
            new Evidence(quote, start, start + quote.Length, GroundingKind.Exact), 0.8, verified, polarity);
    }

    private static MemoryGraphWrite Write(
        string tenant, string user, string memoryId, string content, ExtractedEntity[] entities, ExtractedRelation[] relations,
        string[]? tags = null, string state = "done")
        => new(
            tenant, user,
            new MemoryGraphMemoryNode(memoryId, "fact", 3, new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero), "agent-1", "Helper", "s1", "r1",
                tags ?? [], content, "hash", state),
            entities, relations, "mg-ext/test", new DateTimeOffset(2026, 3, 1, 0, 1, 0, TimeSpan.Zero));

    private (IMemoryGraphStore Store, IMemoryGraphRecordSource Records) Require()
    {
        if (_stores is null)
        {
            Assert.Skip("This adapter's backing infrastructure is not reachable.");
        }

        return _stores.Value;
    }

    [Fact]
    public async Task Replace_StoresTheEvidenceAndReadsItBackUnchanged()
    {
        var (store, records) = Require();
        var tenant = NewTenant();
        var ct = TestContext.Current.CancellationToken;
        var content = "Não trabalho mais na Acme Logística.";
        var acme = Entity(tenant, "u1", "Acme Logística", "organization", content);
        var relation = Relation("m1", MemoryGraphVocabulary.UserSubject, "works_at", acme, content, "Não trabalho mais na Acme Logística", RelationPolarity.Negated, verified: true);

        await store.ReplaceMemoryGraphAsync(Write(tenant, "u1", "m1", content, [acme], [relation], ["work", "history"]), ct);

        var loaded = Assert.Single(await records.LoadUserAsync(tenant, "u1", 10, ct));
        Assert.Equal(("m1", "fact", 3, "agent-1", "Helper"), (loaded.Node.Id, loaded.Node.Category, loaded.Node.Importance, loaded.Node.AgentId, loaded.Node.AgentName));
        Assert.Equal(["work", "history"], loaded.Node.Tags);
        Assert.Equal(("mg-ext/test", "done"), (loaded.Version, loaded.Node.ExtractionState));
        Assert.Equal(new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero), loaded.Node.CreatedAt);
        var entity = Assert.Single(loaded.Entities);
        Assert.Equal((acme.Id, "Acme Logística", "organization"), (entity.Id, entity.Name, entity.Type));
        Assert.Equal((acme.Evidence.Quote, acme.Evidence.Start, acme.Evidence.End), (entity.Evidence.Quote, entity.Evidence.Start, entity.Evidence.End));
        var stored = Assert.Single(loaded.Relations);
        Assert.Equal((RelationPolarity.Negated, true, "works_at", MemoryGraphVocabulary.UserSubject), (stored.Polarity, stored.Verified, stored.Type, stored.SourceId));
        Assert.Equal(relation.Evidence.Quote, stored.Evidence.Quote);
    }

    [Fact]
    public async Task Replace_IsIdempotent_AndSwapsTheDerivedEdgesOfTheMemory()
    {
        var (store, records) = Require();
        var tenant = NewTenant();
        var ct = TestContext.Current.CancellationToken;
        var content = "Trabalho na Acme Logística e moro em Belo Horizonte.";
        var acme = Entity(tenant, "u1", "Acme Logística", "organization", content);
        var city = Entity(tenant, "u1", "Belo Horizonte", "place", content);
        var first = Write(tenant, "u1", "m1", content, [acme, city],
            [Relation("m1", "user", "works_at", acme, content, "Trabalho na Acme Logística"), Relation("m1", "user", "lives_in", city, content, "moro em Belo Horizonte")]);

        await store.ReplaceMemoryGraphAsync(first, ct);
        await store.ReplaceMemoryGraphAsync(first, ct);
        Assert.Equal(2, Assert.Single(await records.LoadUserAsync(tenant, "u1", 10, ct)).Relations.Count);

        await store.ReplaceMemoryGraphAsync(Write(tenant, "u1", "m1", content, [acme], [Relation("m1", "user", "works_at", acme, content, "Trabalho na Acme Logística")]), ct);

        var loaded = Assert.Single(await records.LoadUserAsync(tenant, "u1", 10, ct));
        Assert.Equal(["Acme Logística"], loaded.Entities.Select(entity => entity.Name).ToArray());
        Assert.Equal(["works_at"], loaded.Relations.Select(relation => relation.Type).ToArray());
    }

    [Fact]
    public async Task LoadMemory_ReadsOneRecordById_BoundToTheTenantAndTheUser()
    {
        var (store, records) = Require();
        var tenant = NewTenant();
        var ct = TestContext.Current.CancellationToken;
        var content = "Trabalho na Acme Logística.";
        var acme = Entity(tenant, "u1", "Acme Logística", "organization", content);
        await store.ReplaceMemoryGraphAsync(Write(tenant, "u1", "m1", content, [acme], [Relation("m1", "user", "works_at", acme, content, "Trabalho na Acme Logística")]), ct);
        await store.ReplaceMemoryGraphAsync(Write(tenant, "u1", "m2", "text", [], []), ct);

        var loaded = await records.LoadMemoryAsync(tenant, "u1", "m1", ct);

        Assert.Equal("m1", loaded!.Node.Id);
        Assert.Equal("works_at", Assert.Single(loaded.Relations).Type);
        Assert.Null(await records.LoadMemoryAsync(tenant, "u2", "m1", ct));
        Assert.Null(await records.LoadMemoryAsync(NewTenant(), "u1", "m1", ct));
        Assert.Null(await records.LoadMemoryAsync(tenant, "u1", "missing", ct));
    }

    [Fact]
    public async Task Load_OrdersByTheInstantOfCreation_WhateverTheOffset()
    {
        var (store, records) = Require();
        var tenant = NewTenant();
        var ct = TestContext.Current.CancellationToken;
        MemoryGraphWrite At(string id, DateTimeOffset createdAt)
        {
            var write = Write(tenant, "u1", id, "text", [], []);
            return write with { Memory = write.Memory with { CreatedAt = createdAt } };
        }

        await store.ReplaceMemoryGraphAsync(At("later", new DateTimeOffset(2026, 3, 1, 10, 0, 0, TimeSpan.Zero)), ct);
        await store.ReplaceMemoryGraphAsync(At("earlier", new DateTimeOffset(2026, 3, 1, 11, 0, 0, TimeSpan.FromHours(3))), ct);

        var loaded = await records.LoadUserAsync(tenant, "u1", 1, ct);

        Assert.Equal("later", Assert.Single(loaded).Node.Id);
    }

    [Fact]
    public async Task Delete_RemovesTheMemoryAndItsEvidence_AndOnlyThatMemory()
    {
        var (store, records) = Require();
        var tenant = NewTenant();
        var ct = TestContext.Current.CancellationToken;
        var c1 = "Trabalho na Acme Logística.";
        var c2 = "A Acme Logística fica em Belo Horizonte.";
        var acme = Entity(tenant, "u1", "Acme Logística", "organization", c1);
        var city = Entity(tenant, "u1", "Belo Horizonte", "place", c2);
        await store.ReplaceMemoryGraphAsync(Write(tenant, "u1", "m1", c1, [acme], [Relation("m1", "user", "works_at", acme, c1, "Trabalho na Acme Logística")]), ct);
        await store.ReplaceMemoryGraphAsync(Write(tenant, "u1", "m2", c2, [acme, city], [Relation("m2", acme.Id, "located_in", city, c2, "Acme Logística fica em Belo Horizonte")]), ct);

        Assert.Equal(1, await store.DeleteMemoryAsync(tenant, "u1", "m1", ct));
        Assert.Equal(0, await store.DeleteMemoryAsync(tenant, "u1", "m1", ct));

        var left = Assert.Single(await records.LoadUserAsync(tenant, "u1", 10, ct));
        Assert.Equal("m2", left.Node.Id);
        Assert.Equal(["located_in"], left.Relations.Select(relation => relation.Type).ToArray());
        Assert.Equal(1, await store.DeleteMemoryAsync(tenant, "u1", "m2", ct));
        Assert.Empty(await records.LoadUserAsync(tenant, "u1", 10, ct));
    }

    [Fact]
    public async Task EveryReadAndDelete_IsBoundToTheTenantAndTheUser()
    {
        var (store, records) = Require();
        var tenant = NewTenant();
        var other = NewTenant();
        var ct = TestContext.Current.CancellationToken;
        var content = "Trabalho na Acme Logística.";
        var mine = Entity(tenant, "u1", "Acme Logística", "organization", content);
        var theirs = Entity(tenant, "u2", "Acme Logística", "organization", content);
        var elsewhere = Entity(other, "u1", "Acme Logística", "organization", content);
        await store.ReplaceMemoryGraphAsync(Write(tenant, "u1", "m1", content, [mine], [Relation("m1", "user", "works_at", mine, content, "Trabalho na Acme Logística")]), ct);
        await store.ReplaceMemoryGraphAsync(Write(tenant, "u2", "m1", content, [theirs], [Relation("m1", "user", "works_at", theirs, content, "Trabalho na Acme Logística")]), ct);
        await store.ReplaceMemoryGraphAsync(Write(other, "u1", "m1", content, [elsewhere], [Relation("m1", "user", "works_at", elsewhere, content, "Trabalho na Acme Logística")]), ct);

        Assert.NotEqual(mine.Id, theirs.Id);
        Assert.Empty(await records.LoadUserAsync(tenant, "u3", 10, ct));
        Assert.Equal(mine.Id, Assert.Single(Assert.Single(await records.LoadUserAsync(tenant, "u1", 10, ct)).Entities).Id);
        Assert.Equal(0, await store.DeleteMemoryAsync(tenant, "u3", "m1", ct));
        Assert.Equal(1, await store.DeleteMemoryAsync(tenant, "u2", "m1", ct));
        Assert.Single(await records.LoadUserAsync(tenant, "u1", 10, ct));
        Assert.Single(await records.LoadUserAsync(other, "u1", 10, ct));
    }

    [Fact]
    public async Task DeleteUserAndTenant_RemoveEverythingOfTheScope()
    {
        var (store, records) = Require();
        var tenant = NewTenant();
        var ct = TestContext.Current.CancellationToken;
        var content = "Trabalho na Acme Logística.";
        foreach (var user in new[] { "u1", "u2" })
        {
            var acme = Entity(tenant, user, "Acme Logística", "organization", content);
            await store.ReplaceMemoryGraphAsync(
                Write(tenant, user, "m1", content, [acme], [Relation("m1", "user", "works_at", acme, content, "Trabalho na Acme Logística")]), ct);
            await store.ReplaceMemoryGraphAsync(Write(tenant, user, "m2", "Nada a extrair.", [], [], state: "empty"), ct);
        }

        Assert.Equal(2, await store.DeleteUserAsync(tenant, "u1", ct));
        Assert.Empty(await records.LoadUserAsync(tenant, "u1", 10, ct));
        Assert.Equal(["u2"], await store.ListUserIdsAsync(tenant, 10, null, ct));
        Assert.Equal(2, await store.DeleteTenantAsync(tenant, ct));
        Assert.Empty(await store.ListUserIdsAsync(tenant, 10, null, ct));
    }

    [Fact]
    public async Task Listing_PagesMemoryIdsAndUsers_AndCountsPerUser()
    {
        var (store, records) = Require();
        var tenant = NewTenant();
        var ct = TestContext.Current.CancellationToken;
        var content = "Trabalho na Acme Logística e moro em Belo Horizonte.";
        var acme = Entity(tenant, "alice", "Acme Logística", "organization", content);
        var city = Entity(tenant, "alice", "Belo Horizonte", "place", content);
        await store.ReplaceMemoryGraphAsync(Write(tenant, "alice", "m1", content, [acme, city],
            [Relation("m1", "user", "works_at", acme, content, "Trabalho na Acme Logística"), Relation("m1", "user", "lives_in", city, content, "moro em Belo Horizonte")]), ct);
        await store.ReplaceMemoryGraphAsync(Write(tenant, "alice", "m2", content, [acme], [Relation("m2", "user", "works_at", acme, content, "Trabalho na Acme Logística")]), ct);
        await store.ReplaceMemoryGraphAsync(Write(tenant, "bob", "m3", "Nada a extrair.", [], [], state: "empty"), ct);

        Assert.Equal(["m1", "m2"], await store.ListMemoryIdsAsync(tenant, "alice", 10, null, ct));
        Assert.Equal(["m2"], await store.ListMemoryIdsAsync(tenant, "alice", 10, "m1", ct));
        Assert.Equal(["alice", "bob"], await store.ListUserIdsAsync(tenant, 10, null, ct));
        Assert.Equal(["bob"], await store.ListUserIdsAsync(tenant, 10, "alice", ct));

        var users = await records.ListUsersAsync(tenant, null, 10, 0, ct);
        Assert.Equal(["alice", "bob"], users.Select(user => user.UserId).ToArray());
        Assert.Equal((2, 2, 2), (users[0].Memories, users[0].Entities, users[0].Relations));
        Assert.Equal((1, 0, 0), (users[1].Memories, users[1].Entities, users[1].Relations));
        Assert.Equal(["bob"], (await records.ListUsersAsync(tenant, "BO", 10, 0, ct)).Select(user => user.UserId).ToArray());
        Assert.Equal(["bob"], (await records.ListUsersAsync(tenant, null, 1, 1, ct)).Select(user => user.UserId).ToArray());
    }
}

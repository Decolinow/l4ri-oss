#pragma warning disable xUnit1051 // in-process fakes: there is nothing to cancel
using Lari.AI.Core.Memory.Graph;
using Lari.AI.Runtime.Memory.Graph;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Graph;

public sealed class InMemoryMemoryGraphStoreTests
{
    private static readonly MemoryGraphLimits Limits = new(100, 300);

    private static MemoryGraphWrite Write(
        string user, string memoryId, string content, ExtractedEntity[] entities, ExtractedRelation[] relations,
        string category = "fact", string[]? tags = null, string? agent = null, DateTimeOffset? created = null)
        => new(
            "t1", user,
            new MemoryGraphMemoryNode(memoryId, category, 3, created ?? DateTimeOffset.Parse("2026-03-01T00:00:00Z"), agent, null, null, null, tags ?? [], content, "h", "done"),
            entities, relations, "mg-ext/test", DateTimeOffset.Parse("2026-03-01T00:01:00Z"));

    private static async Task<InMemoryMemoryGraphStore> Seed()
    {
        var store = new InMemoryMemoryGraphStore();
        var c1 = "Trabalho na Acme Logística e moro em Belo Horizonte.";
        var acme = Extraction.Entity("Acme Logística", "organization", c1);
        var city = Extraction.Entity("Belo Horizonte", "place", c1);
        await store.ReplaceMemoryGraphAsync(Write("u1", "m1", c1, [acme, city],
        [
            Extraction.Relation("m1", "user", "works_at", acme, c1, "Trabalho na Acme Logística"),
            Extraction.Relation("m1", "user", "lives_in", city, c1, "moro em Belo Horizonte")
        ], tags: ["work"], agent: "a1"), default);

        var c2 = "Não trabalho mais na Acme Logística.";
        await store.ReplaceMemoryGraphAsync(Write("u1", "m2", c2, [acme],
        [
            Extraction.Relation("m2", "user", "works_at", acme, c2, "Não trabalho mais na Acme Logística", RelationPolarity.Negated)
        ], category: "history", created: DateTimeOffset.Parse("2026-04-01T00:00:00Z")), default);

        var c3 = "A Acme Logística fica em Belo Horizonte.";
        await store.ReplaceMemoryGraphAsync(Write("u1", "m3", c3, [acme, city],
        [
            Extraction.Relation("m3", acme.Id, "located_in", city, c3, "Acme Logística fica em Belo Horizonte", verified: true)
        ], created: DateTimeOffset.Parse("2026-05-01T00:00:00Z")), default);

        var other = "Trabalho na Acme Logística.";
        await store.ReplaceMemoryGraphAsync(Write("u2", "m9", other, [acme],
        [
            Extraction.Relation("m9", "user", "works_at", acme, other, "Trabalho na Acme Logística")
        ]), default);
        return store;
    }

    [Fact]
    public async Task GetMemory_ReachesARecordOlderThanTheNewestOnesAViewReads()
    {
        var store = new InMemoryMemoryGraphStore();
        var start = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
        for (var index = 0; index <= RecordBackedMemoryGraphExplorer.MaximumRecords; index++)
        {
            await store.ReplaceMemoryGraphAsync(Write("u1", $"m{index}", "text", [], [], created: start.AddSeconds(index)), default);
        }

        Assert.Equal("m0", (await store.GetMemoryAsync("t1", "u1", "m0", default))!.MemoryId);
        Assert.Null(await store.GetMemoryAsync("t1", "u2", "m0", default));
    }

    [Fact]
    public async Task Export_OverTheLimit_KeepsTheNewestMemories()
    {
        var store = await Seed();

        var exported = await store.ExportUserAsync("t1", "u1", 2, default);

        Assert.Equal(["m2", "m3"], exported.Select(item => item.MemoryId).ToArray());
    }

    [Fact]
    public async Task Graph_AggregatesEntitiesAndEdges_AndKeepsAffirmedAndNegatedApart()
    {
        var store = await Seed();

        var view = await store.GetGraphAsync("t1", "u1", new MemoryGraphFilter(), Limits, default);

        Assert.Equal(3, view.Totals.Memories);
        Assert.Equal(2, view.Totals.Entities);
        Assert.Equal(4, view.Totals.Relations);
        Assert.Equal(3, view.Totals.MemoriesExtracted);
        Assert.Contains(view.Nodes, node => node.Kind == "user");
        var acme = Assert.Single(view.Nodes, node => node.Label == "Acme Logística");
        Assert.Equal(3, acme.Mentions);
        var worksAt = view.Edges.Where(edge => edge.Type == "works_at").ToList();
        Assert.Equal(["affirmed", "negated"], worksAt.Select(edge => edge.Polarity).Order().ToArray());
        Assert.All(worksAt, edge => Assert.Equal(1, edge.EvidenceCount));
        Assert.True(view.Edges.Single(edge => edge.Type == "located_in").Verified);
        Assert.False(view.Truncated);
        Assert.Equal("mg-ext/test", view.ExtractorVersion);
    }

    [Fact]
    public async Task Graph_Filters_ByCategoryTagAgentDateTypeAndConfidence()
    {
        var store = await Seed();

        var history = await store.GetGraphAsync("t1", "u1", new MemoryGraphFilter { Category = "history" }, Limits, default);
        Assert.Single(history.Edges);
        Assert.Equal("negated", history.Edges[0].Polarity);

        var tagged = await store.GetGraphAsync("t1", "u1", new MemoryGraphFilter { Tags = ["work"], AgentId = "a1" }, Limits, default);
        Assert.Equal(2, tagged.Edges.Count);

        var recent = await store.GetGraphAsync("t1", "u1", new MemoryGraphFilter { From = DateTimeOffset.Parse("2026-04-15T00:00:00Z") }, Limits, default);
        Assert.Equal(["located_in"], recent.Edges.Select(edge => edge.Type).ToArray());

        var places = await store.GetGraphAsync("t1", "u1", new MemoryGraphFilter { EntityType = "place" }, Limits, default);
        Assert.Equal(["Belo Horizonte"], places.Nodes.Where(node => node.Kind == "entity").Select(node => node.Label).ToArray());

        var strict = await store.GetGraphAsync("t1", "u1", new MemoryGraphFilter { MinConfidence = 0.95 }, Limits, default);
        Assert.Empty(strict.Nodes);

        var verified = await store.GetGraphAsync("t1", "u1", new MemoryGraphFilter { VerifiedOnly = true }, Limits, default);
        Assert.Equal(["located_in"], verified.Edges.Select(edge => edge.Type).ToArray());

        var text = await store.GetGraphAsync("t1", "u1", new MemoryGraphFilter { Text = "belo horizonte" }, Limits, default);
        Assert.Contains(text.Nodes, node => node.Label == "Belo Horizonte");
    }

    [Fact]
    public async Task Graph_IsCapped_AndSaysSo()
    {
        var store = await Seed();

        var view = await store.GetGraphAsync("t1", "u1", new MemoryGraphFilter(), new MemoryGraphLimits(2, 300), default);

        Assert.True(view.Truncated);
        Assert.Equal(1, view.Nodes.Count(node => node.Kind == "entity"));
        Assert.All(view.Edges, edge => Assert.True(edge.Source == "user" || view.Nodes.Any(node => node.Id == edge.Source)));
    }

    [Fact]
    public async Task EachUserSeesOnlyTheirOwnGraph_AndAnotherUsersNodeIsNotFound()
    {
        var store = await Seed();
        var acmeId = (await store.GetGraphAsync("t1", "u1", new MemoryGraphFilter(), Limits, default)).Nodes.First(node => node.Kind == "entity").Id;

        var theirs = await store.GetGraphAsync("t1", "u2", new MemoryGraphFilter(), Limits, default);
        Assert.Equal(1, theirs.Totals.Memories);
        Assert.Null(await store.GetNodeAsync("t1", "u3", acmeId, 10, 10, default));
        Assert.Null(await store.GetNodeAsync("t2", "u1", acmeId, 10, 10, default));
        Assert.Null(await store.GetMemoryAsync("t1", "u2", "m1", default));
        Assert.Empty(await store.ExportUserAsync("t1", "u3", 10, default));
    }

    [Fact]
    public async Task NodeDetail_ListsNeighboursWithPolarityAndEvidenceQuotes()
    {
        var store = await Seed();
        var view = await store.GetGraphAsync("t1", "u1", new MemoryGraphFilter(), Limits, default);
        var acme = view.Nodes.Single(node => node.Label == "Acme Logística");

        var detail = (await store.GetNodeAsync("t1", "u1", acme.Id, 10, 10, default))!;

        Assert.Equal(3, detail.Node.MemoryCount);
        Assert.Contains(detail.Neighbours, n => n.Node.Id == "user" && n.Polarity == "negated" && n.Direction == "in");
        Assert.Contains(detail.Neighbours, n => n.Node.Label == "Belo Horizonte" && n.Via == "located_in" && n.Direction == "out");
        Assert.True(detail.TotalEvidence >= 3);
        Assert.All(detail.Evidence, item => Assert.False(string.IsNullOrEmpty(item.Quote)));
        Assert.Single((await store.GetNodeAsync("t1", "u1", acme.Id, 1, 1, default))!.Evidence);
    }

    [Fact]
    public async Task MemoryDetailAndExport_CarryTheEvidenceAndPolarity()
    {
        var store = await Seed();

        var detail = (await store.GetMemoryAsync("t1", "u1", "m2", default))!;
        var export = await store.ExportUserAsync("t1", "u1", 100, default);

        Assert.Equal("done", detail.ExtractionState);
        var relation = Assert.Single(detail.Relations);
        Assert.Equal(("negated", "user", "Acme Logística"), (relation.Polarity, relation.SourceLabel, relation.TargetLabel));
        Assert.Equal(["m1", "m2", "m3"], export.Select(item => item.MemoryId).ToArray());
    }

    [Fact]
    public async Task DeletingAMemory_RemovesItsEvidenceAndAnEntityNobodyMentionsAnymore()
    {
        var store = await Seed();

        Assert.Equal(1, await store.DeleteMemoryAsync("t1", "u1", "m1", default));
        Assert.Equal(0, await store.DeleteMemoryAsync("t1", "u1", "m1", default));
        var view = await store.GetGraphAsync("t1", "u1", new MemoryGraphFilter(), Limits, default);
        Assert.Equal(2, view.Totals.Memories);
        Assert.DoesNotContain(view.Edges, edge => edge.Type == "lives_in");

        await store.DeleteMemoryAsync("t1", "u1", "m3", default);
        await store.DeleteMemoryAsync("t1", "u1", "m2", default);
        Assert.Empty((await store.GetGraphAsync("t1", "u1", new MemoryGraphFilter(), Limits, default)).Nodes);
        Assert.Equal(1, (await store.GetGraphAsync("t1", "u2", new MemoryGraphFilter(), Limits, default)).Totals.Memories);
    }

    [Fact]
    public async Task DeleteUserAndTenant_RemoveEverythingOfTheScope()
    {
        var store = await Seed();

        Assert.Equal(3, await store.DeleteUserAsync("t1", "u1", default));
        Assert.Equal(["u2"], await store.ListUserIdsAsync("t1", 10, null, default));
        Assert.Equal(1, await store.DeleteTenantAsync("t1", default));
        Assert.Empty(await store.ListUserIdsAsync("t1", 10, null, default));
    }

    [Fact]
    public async Task ListUsers_CountsPerUser_AndMemoryIdsPageInOrdinalOrder()
    {
        var store = await Seed();

        var users = await store.ListUsersAsync("t1", null, 10, 0, default);

        Assert.Equal(["u1", "u2"], users.Select(user => user.UserId).ToArray());
        Assert.Equal((3, 2, 4), (users[0].Memories, users[0].Entities, users[0].Relations));
        Assert.Equal(["u2"], (await store.ListUsersAsync("t1", "2", 10, 0, default)).Select(user => user.UserId).ToArray());
        Assert.Equal(["m1", "m2"], await store.ListMemoryIdsAsync("t1", "u1", 2, null, default));
        Assert.Equal(["m3"], await store.ListMemoryIdsAsync("t1", "u1", 2, "m2", default));
    }

    [Fact]
    public async Task Recall_FindsMemoriesThatMentionTheEntity_AndThoseOneRelationAway()
    {
        var store = new InMemoryMemoryGraphStore();
        var c1 = "Trabalho na Acme Logística.";
        var acme = Extraction.Entity("Acme Logística", "organization", c1);
        var c2 = "A Acme Logística fica em Belo Horizonte.";
        var city = Extraction.Entity("Belo Horizonte", "place", c2);
        var acme2 = acme;
        var c3 = "Belo Horizonte tem muitas montanhas.";
        var city3 = Extraction.Entity("Belo Horizonte", "place", c3);
        await store.ReplaceMemoryGraphAsync(Write("u1", "m1", c1, [acme], []), default);
        await store.ReplaceMemoryGraphAsync(Write("u1", "m2", c2, [acme2, city],
            [Extraction.Relation("m2", acme2.Id, "located_in", city, c2, "Acme Logística fica em Belo Horizonte")]), default);
        await store.ReplaceMemoryGraphAsync(Write("u1", "m3", c3, [city3], []), default);

        var hits = await store.FindRelatedMemoriesAsync("t1", "u1", "Onde fica a acme logistica?", 10, default);

        var byMemory = hits.ToDictionary(hit => hit.MemoryId);
        Assert.Equal(1.0, byMemory["m1"].Score);
        Assert.Equal(1.0, byMemory["m2"].Score);
        Assert.Equal(0.6, byMemory["m3"].Score);
        Assert.True(byMemory["m3"].ViaRelation);
        Assert.Empty(await store.FindRelatedMemoriesAsync("t1", "u1", "nada a ver", 10, default));
        Assert.Empty(await store.FindRelatedMemoriesAsync("t1", "u2", "acme logistica", 10, default));
        Assert.Single(await store.FindRelatedMemoriesAsync("t1", "u1", "acme logistica", 1, default));
    }

    [Fact]
    public async Task Graph_HintsEntitiesThatMightBeTheSame_WithoutMergingOrCountingThem()
    {
        var store = new InMemoryMemoryGraphStore();
        var content = "Conheço Ana Souza e Ana.";
        var full = Extraction.Entity("Ana Souza", "person", content);
        var short1 = Extraction.Entity("Ana", "person", content);
        await store.ReplaceMemoryGraphAsync(Write("u1", "m1", content, [full, short1],
            [Extraction.Relation("m1", "user", "knows", full, content, "Conheço Ana Souza"), Extraction.Relation("m1", "user", "knows", short1, content, "Conheço Ana")]), default);

        var view = await store.GetGraphAsync("t1", "u1", new MemoryGraphFilter(), Limits, default);

        Assert.Equal(2, view.Totals.Entities);
        Assert.Equal(2, view.Totals.Relations);
        var hint = Assert.Single(view.Edges, edge => edge.Hint == true);
        Assert.Equal("possibly_same", hint.Kind);
    }

    [Fact]
    public async Task ReplacingAMemory_SwapsItsDerivedEdges()
    {
        var store = await Seed();
        var c = "Moro em Belo Horizonte.";
        var city = Extraction.Entity("Belo Horizonte", "place", c);

        await store.ReplaceMemoryGraphAsync(Write("u1", "m1", c, [city], [Extraction.Relation("m1", "user", "lives_in", city, c, "Moro em Belo Horizonte")]), default);

        var detail = (await store.GetMemoryAsync("t1", "u1", "m1", default))!;
        Assert.Single(detail.Entities);
        Assert.Equal(3, (await store.GetGraphAsync("t1", "u1", new MemoryGraphFilter(), Limits, default)).Totals.Memories);
    }
}

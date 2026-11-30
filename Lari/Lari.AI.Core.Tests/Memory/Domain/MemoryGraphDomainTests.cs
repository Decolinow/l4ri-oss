using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Graph;
using Xunit;

namespace Lari.AI.Core.Tests.Memory.Domain;

public sealed class MemoryGraphDomainTests
{
    [Fact]
    public void BuiltInVocabulary_HasTheClosedTypesWithoutConceptOrOther()
    {
        var vocabulary = MemoryGraphVocabulary.BuiltIn;

        Assert.Equal(["person", "organization", "place", "product", "technology", "project", "event"], vocabulary.EntityTypes);
        Assert.DoesNotContain("concept", vocabulary.EntityTypes);
        Assert.DoesNotContain("other", vocabulary.EntityTypes);
        Assert.Equal(13, vocabulary.RelationTypes.Count);
    }

    [Theory]
    [InlineData("works_at", "user", "organization", true)]
    [InlineData("works_at", "organization", "person", false)]
    [InlineData("works_at", "user", "place", false)]
    [InlineData("lives_in", "person", "place", true)]
    [InlineData("created_by", "product", "person", true)]
    [InlineData("created_by", "user", "person", false)]
    [InlineData("family_of", "user", "person", true)]
    [InlineData("unknown_relation", "user", "person", false)]
    public void Accepts_FollowsTheDomainAndRangeTable(string relation, string subject, string target, bool expected)
        => Assert.Equal(expected, MemoryGraphVocabulary.BuiltIn.Accepts(relation, subject, target));

    [Fact]
    public void Extend_AddsValidatedTypes()
    {
        var vocabulary = MemoryGraphVocabulary.Extend(
            ["pet"],
            [new MemoryGraphRelationType("adopted", ["user", "person"], ["pet"], false, true)]);

        Assert.True(vocabulary.IsEntityType("pet"));
        Assert.True(vocabulary.Accepts("adopted", "user", "pet"));
        Assert.True(vocabulary.Accepts("works_at", "user", "organization"));
    }

    [Theory]
    [InlineData("Pet")]
    [InlineData("1pet")]
    [InlineData("p")]
    [InlineData("other")]
    [InlineData("user")]
    public void Extend_RejectsABadOrReservedEntityTypeId(string id)
        => Assert.Throws<ArgumentException>(() => MemoryGraphVocabulary.Extend([id], []));

    [Fact]
    public void Extend_RejectsARelationOverAnUnknownTypeAndADuplicate()
    {
        Assert.Throws<ArgumentException>(() => MemoryGraphVocabulary.Extend(
            [], [new MemoryGraphRelationType("adopted", ["user"], ["pet"], false, true)]));
        Assert.Throws<ArgumentException>(() => MemoryGraphVocabulary.Extend(["person"], []));
        Assert.Throws<ArgumentException>(() => MemoryGraphVocabulary.Extend(
            [], [new MemoryGraphRelationType("works_at", ["user"], ["organization"], false, true)]));
    }

    [Fact]
    public void Extend_RejectsMoreTypesThanTheLimit()
    {
        var many = Enumerable.Range(0, MemoryGraphVocabulary.MaxEntityTypes).Select(i => $"type_{(char)('a' + i % 26)}{(char)('a' + i / 26)}").ToArray();
        Assert.Throws<ArgumentException>(() => MemoryGraphVocabulary.Extend(many, []));
    }

    [Fact]
    public void Tags_AreFoldedDeduplicatedAndBounded()
    {
        Assert.Null(MemoryTags.Normalize(null));
        Assert.Null(MemoryTags.Normalize([" ", ""]));
        Assert.Equal(["billing", "q4-plan"], MemoryTags.Normalize(["Billing", " Q4  Plan ", "billing"]));
        Assert.Throws<ArgumentException>(() => MemoryTags.Normalize(["a"]));
        Assert.Throws<ArgumentException>(() => MemoryTags.Normalize([new string('x', 33)]));
        Assert.Throws<ArgumentException>(() => MemoryTags.Normalize(Enumerable.Range(0, 9).Select(i => $"tag-{i}").ToArray()));
    }

    [Fact]
    public void MapQuery_FiltersLiveWritesOfTheTenantAndPagesByKeyset()
    {
        var now = DateTimeOffset.Parse("2026-11-20T10:00:00Z");
        var agent = Guid.NewGuid();
        var entries = new List<MemoryAuditEntry>();
        for (var i = 0; i < 5; i++)
        {
            entries.Add(Write("t", "u", $"m-{i}", now.AddMinutes(-i)) with
            {
                Category = i % 2 == 0 ? "preference" : "decision",
                Tags = i < 3 ? ["billing"] : ["ops"],
                AgentId = i == 0 ? new AgentId(agent) : null
            });
        }

        entries.Add(Write("t", "u", "gone", now) with { DeletedAt = now });
        entries.Add(Write("other", "u", "foreign", now));
        entries.Add(Write("t", "v", "other-user", now));

        var page = MemoryMapQueryEvaluator.Query(entries, "t", new MemoryMapQuery("u", Limit: 2));
        Assert.Equal(["m-0", "m-1"], page.Items.Select(item => item.MemoryId));
        Assert.True(page.Truncated);

        var next = MemoryMapQueryEvaluator.Query(entries, "t", new MemoryMapQuery("u", Limit: 2, After: page.Next));
        Assert.Equal(["m-2", "m-3"], next.Items.Select(item => item.MemoryId));

        var last = MemoryMapQueryEvaluator.Query(entries, "t", new MemoryMapQuery("u", Limit: 2, After: next.Next));
        Assert.Equal(["m-4"], last.Items.Select(item => item.MemoryId));
        Assert.False(last.Truncated);
        Assert.Null(last.Next);

        Assert.Equal(["m-0", "m-1", "m-2"], MemoryMapQueryEvaluator.Filter(entries, "t", new MemoryMapQuery("u", Tags: ["Billing"])).Select(item => item.MemoryId));
        Assert.Equal(["m-1", "m-3"], MemoryMapQueryEvaluator.Filter(entries, "t", new MemoryMapQuery("u", Category: "DECISION")).Select(item => item.MemoryId));
        Assert.Equal(["m-0"], MemoryMapQueryEvaluator.Filter(entries, "t", new MemoryMapQuery("u", AgentId: agent)).Select(item => item.MemoryId));
    }

    [Fact]
    public void MapQuery_GroupsByCategoryTagAndPeriod()
    {
        var entries = new[]
        {
            Write("t", "u", "a", DateTimeOffset.Parse("2026-11-16T10:00:00Z")) with { Category = "preference", Tags = ["x", "y"] },
            Write("t", "u", "b", DateTimeOffset.Parse("2026-11-22T10:00:00Z")) with { Category = "preference", Tags = ["x"] },
            Write("t", "u", "c", DateTimeOffset.Parse("2026-12-01T10:00:00Z")) with { Category = "decision" }
        };
        var query = new MemoryMapQuery("u");

        Assert.Equal(
            [new MemoryMapGroup("preference", 2), new MemoryMapGroup("decision", 1)],
            MemoryMapQueryEvaluator.Count(entries, "t", query, MemoryMapGroupBy.Category).Groups);
        Assert.Equal(
            [new MemoryMapGroup("x", 2), new MemoryMapGroup("y", 1)],
            MemoryMapQueryEvaluator.Count(entries, "t", query, MemoryMapGroupBy.Tag).Groups);
        Assert.Equal(
            [new MemoryMapGroup("2026-11", 2), new MemoryMapGroup("2026-12", 1)],
            MemoryMapQueryEvaluator.Count(entries, "t", query, MemoryMapGroupBy.Month).Groups);
        // 2026-11-16 is a Monday, 2026-11-22 a Sunday of the same week, 2026-12-01 a Tuesday.
        Assert.Equal(
            [new MemoryMapGroup("2026-11-16", 2), new MemoryMapGroup("2026-11-30", 1)],
            MemoryMapQueryEvaluator.Count(entries, "t", query, MemoryMapGroupBy.Week).Groups);
    }

    private static MemoryAuditEntry Write(string tenant, string user, string memoryId, DateTimeOffset at)
        => new(Guid.CreateVersion7(), tenant, user, MemoryAuditAction.Write, $"excerpt {memoryId}", at) { MemoryId = memoryId };
}

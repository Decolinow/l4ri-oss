using Lari.AI.Graph.Neo4j.Storage;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Domain;

/// <summary>The terms the Neo4j memory backend searches for: no one-letter terms and no function words, which match nearly every memory as a substring.</summary>
public sealed class Neo4jMemorySearchTermsTests
{
    [Theory]
    [InlineData("a b c", 0)]
    [InlineData("what is the plan", 2)]
    [InlineData("  ", 0)]
    [InlineData("coffee shop", 2)]
    public void OnlyTermsThatCanNarrowTheSearchAreKept(string query, int expected)
        => Assert.Equal(expected, Neo4jMemoryBackend.SearchTerms(query).Length);

    [Fact]
    public void TheKeptTermsKeepTheirOrderAndSpelling()
        => Assert.Equal(["Plan", "Q3", "budget"], Neo4jMemoryBackend.SearchTerms("the Plan of Q3 and a budget"));
}

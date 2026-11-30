using Lari.AI.Graph.Neo4j.Storage;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Domain;

public sealed class Neo4jKeywordQueryTests
{
    [Theory]
    [InlineData("what is C++ (v2)?", "what is c v2")]
    [InlineData("content:secret", "content secret")]
    [InlineData("\"unbalanced", "unbalanced")]
    [InlineData("a AND", "a and")]
    [InlineData("foo/bar", "foo bar")]
    [InlineData("Alpha OR beta NOT gamma", "alpha or beta not gamma")]
    [InlineData("alpha alpha ALPHA", "alpha")]
    public void ToSafeLuceneQuery_KeepsOnlyLowerCasedWordTerms(string query, string expected)
        => Assert.Equal(expected, Neo4jKeywordRetrievalBackend.ToSafeLuceneQuery(query));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("~")]
    [InlineData("+ - && || ! ( ) { } [ ] ^ \" ~ * ? : \\ /")]
    public void ToSafeLuceneQuery_ReturnsNullWhenThereIsNoTerm(string query)
        => Assert.Null(Neo4jKeywordRetrievalBackend.ToSafeLuceneQuery(query));

    [Fact]
    public void ToSafeLuceneQuery_KeepsAtMostThirtyTwoTerms()
    {
        var query = string.Join(' ', Enumerable.Range(0, 100).Select(i => $"term{i}"));

        var safe = Neo4jKeywordRetrievalBackend.ToSafeLuceneQuery(query);

        Assert.Equal(32, safe!.Split(' ').Length);
    }
}

using System.Text.Json;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Agents.Execution.Cli;
using Lari.AI.Runtime.Retrieval.Application;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Application;

public sealed class AnswerCitationRuleTests
{
    private static RetrievedCitation Passage(string document, string chunk, string title, string? section = null, string? pages = null)
        => new(document, chunk, title, section, document + chunk, pages);

    private static readonly RetrievedCitation[] Retrieved =
    [
        Passage("a", "0", "Handbook.pdf", "Leave > Annual", "3"),
        Passage("a", "1", "Handbook.pdf", "Pay", "7-8"),
        Passage("b", "0", "Price list")
    ];

    private static string[] Cited(string answer)
        => AnswerCitationRule.Select(answer, Retrieved).Select(c => c.DocumentId + c.ChunkIndex).ToArray();

    [Theory]
    [InlineData("Twenty days.", new string[0])]
    [InlineData("See the Price list.", new[] { "b0" })]
    [InlineData("see the price  list", new[] { "b0" })]
    [InlineData("The price listing changed.", new string[0])]
    [InlineData("Twenty days [Handbook].", new[] { "a0", "a1" })]
    [InlineData("Twenty days [Handbook.pdf, page 3].", new[] { "a0" })]
    [InlineData("Paid monthly (Handbook, p. 8)", new[] { "a1" })]
    [InlineData("São vinte dias (Handbook, página 3).", new[] { "a0" })]
    [InlineData("Twenty days [Handbook, section Annual].", new[] { "a0" })]
    [InlineData("Paid monthly [Handbook, chunk 1].", new[] { "a1" })]
    [InlineData("Twenty days [Handbook, page 99].", new[] { "a0", "a1" })]
    [InlineData("Twenty days [Handbook] and the fee is on page 3.", new[] { "a0", "a1" })]
    public void OnlyTheDocumentsAndPlacesTheAnswerNamesAreCited(string answer, string[] expected)
        => Assert.Equal(expected, Cited(answer));

    [Fact]
    public void StoredEventsOfTheRunGiveBackTheRetrievedPassages()
    {
        var run = new AgentRunId(Guid.NewGuid());
        var data = JsonSerializer.SerializeToElement(new
        {
            citations = new[] { new { documentId = "a", chunkIndex = "0", title = "Handbook", sectionPath = (string?)null, pages = "3", contentSha256 = "h" } }
        });
        var own = new AgentRunEvent(AgentRunEventType.CitationsRecorded, "x", DateTimeOffset.UtcNow) { RunId = run, Data = data };
        var childs = own with { SourceRunId = new AgentRunId(Guid.NewGuid()) };

        var passage = Assert.Single(AnswerCitationRule.FromEvents([own, childs], run));

        Assert.Equal(new RetrievedCitation("a", "0", "Handbook", null, "h", "3"), passage);
    }
}

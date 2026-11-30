using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Runtime.Retrieval.Application;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Application;

public sealed class HeuristicMetadataSuggestionServiceTests
{
    private readonly HeuristicMetadataSuggestionService _service = new();

    [Fact]
    public void Suggest_UsesFirstMarkdownHeadingAsTitle()
    {
        var result = _service.Suggest(
            "notes.txt",
            "# Refund Policy\n\nCustomers can request a refund within thirty days of purchase, " +
            "provided the item is unused and the original receipt is presented at the store.",
            maxKeywords: 12,
            llmAvailable: false);

        Assert.Equal("Refund Policy", result.Suggestions.SuggestedTitle);
    }

    [Fact]
    public void Suggest_FallsBackToFileNameWhenNoHeadingPresent()
    {
        var result = _service.Suggest(
            "quarterly-report-2026.txt",
            "This document contains a summary of quarterly results without any heading markers.",
            maxKeywords: 12,
            llmAvailable: false);

        Assert.Equal("quarterly-report-2026", result.Suggestions.SuggestedTitle);
    }

    [Fact]
    public void Suggest_DeduplicatesKeywordsCaseInsensitivelyAndRespectsMax()
    {
        var text = string.Join(
            " ",
            Enumerable.Repeat(
                "Refund refund REFUND policy policy customer support support support store receipt purchase item unused",
                3));

        var result = _service.Suggest("refunds.md", text, maxKeywords: 5, llmAvailable: false);

        Assert.True(result.Suggestions.SuggestedKeywords.Count <= 5);
        Assert.Equal(
            result.Suggestions.SuggestedKeywords.Count,
            result.Suggestions.SuggestedKeywords
                .Select(keyword => keyword.ToLowerInvariant())
                .Distinct()
                .Count());
    }

    [Fact]
    public void Suggest_NeverInventsKeywordsAbsentFromContent()
    {
        var result = _service.Suggest(
            "policy.md",
            "Refund policy applies to unused items returned within thirty days.",
            maxKeywords: 12,
            llmAvailable: false);

        foreach (var keyword in result.Suggestions.SuggestedKeywords)
        {
            Assert.Contains(keyword, "Refund policy applies to unused items returned within thirty days.",
                StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Suggest_RemovesStopwordsAndNumericOnlyTokens()
    {
        var result = _service.Suggest(
            "policy.md",
            "The refund policy 2026 applies when the item and the receipt are with the customer.",
            maxKeywords: 12,
            llmAvailable: false);

        Assert.DoesNotContain(result.Suggestions.SuggestedKeywords, keyword => keyword.Equals("the", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(result.Suggestions.SuggestedKeywords, keyword => keyword == "2026");
    }

    [Fact]
    public void Suggest_WarnsWhenContentIsShort()
    {
        var result = _service.Suggest("empty.txt", "Too short.", maxKeywords: 12, llmAvailable: false);

        Assert.Contains(result.Warnings, warning => warning.Contains("short", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Suggest_WarnsWhenNoKeywordsFound()
    {
        var result = _service.Suggest("empty.txt", string.Empty, maxKeywords: 12, llmAvailable: false);

        Assert.Empty(result.Suggestions.SuggestedKeywords);
        Assert.Contains(result.Warnings, warning => warning.Contains("No relevant keywords", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Suggest_LeavesDescriptionNullAndSourceNone()
    {
        var result = _service.Suggest("policy.md", "Refund policy content here for testing purposes only.", 12, false);

        Assert.Null(result.Suggestions.SuggestedDescription);
        Assert.Equal(RagDescriptionSource.None, result.Suggestions.DescriptionSource);
    }
}

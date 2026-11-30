using Lari.AI.Core.Documents.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Documents.Chunking;
using Xunit;

namespace Lari.AI.Documents.Tests.Utilities.Domain;

public sealed class DocumentChunkingTests
{
    [Fact]
    public async Task Chunk_NeverExceedsFourCharactersPerRequestedToken()
    {
        var text = new string('x', 20_000);

        var chunks = (await new MarkdownAwareChunker().ChunkAsync(
                text, maxTokensPerChunk: 100, overlapTokens: 0, cancellationToken: TestContext.Current.CancellationToken))
            .ToArray();

        Assert.NotEmpty(chunks);
        Assert.All(chunks, chunk => Assert.True(chunk.Content.Length <= 400, $"chunk of {chunk.Content.Length} characters"));
        Assert.Equal(text.Length, chunks.Sum(chunk => chunk.Content.Length));
    }

    [Fact]
    public async Task ChunkAsync_MarkdownHeadings_RecordTheSectionPathAndKeepTheHeadingText()
    {
        const string text = "# Handbook\n\nIntro line.\n\n## Leave\nTwenty days per year.\n\n## Security\nReport incidents.\n\n### Phishing\nDo not click.";

        var chunks = (await new MarkdownAwareChunker().ChunkAsync(text, maxTokensPerChunk: 12, cancellationToken: TestContext.Current.CancellationToken))
            .ToArray();

        string? PathOf(string fragment) => chunks.Single(chunk => chunk.Content.Contains(fragment)).Metadata!.TryGetValue("sectionPath", out var path) ? path as string : null;
        Assert.Equal("Handbook", PathOf("Intro line."));
        Assert.Equal("Handbook > Leave", PathOf("Twenty days"));
        Assert.Equal("Handbook > Security", PathOf("Report incidents."));
        Assert.Equal("Handbook > Security > Phishing", PathOf("Do not click."));
        Assert.Contains(chunks, chunk => chunk.Content.Contains("## Leave"));
    }

    [Fact]
    public async Task ChunkAsync_ExtractedWordText_RecordsTheSectionPath()
    {
        // The text a Word document is extracted to: headings rendered as Markdown, one line before their paragraph.
        var model = new DocumentModel(
        [
            new HeadingBlock(1, "Employee handbook"),
            new HeadingBlock(2, "Annual leave"),
            new ParagraphBlock("Every employee has 20 working days."),
            new HeadingBlock(2, "Remote work"),
            new ParagraphBlock("Two days per week from home.")
        ]);
        var text = ToMarkdownVisitor.Visit(model).Replace("\r\n", "\n");

        var chunks = (await new MarkdownAwareChunker().ChunkAsync(text, maxTokensPerChunk: 14, cancellationToken: TestContext.Current.CancellationToken))
            .ToArray();

        var leave = chunks.Single(chunk => chunk.Content.Contains("20 working days"));
        Assert.Equal("Employee handbook > Annual leave", leave.Metadata!["sectionPath"]);
        var remote = chunks.Single(chunk => chunk.Content.Contains("Two days per week"));
        Assert.Equal("Employee handbook > Remote work", remote.Metadata!["sectionPath"]);
    }

    [Fact]
    public async Task ChunkAsync_WithoutHeadings_HasNoSectionPath()
    {
        var chunks = (await new MarkdownAwareChunker().ChunkAsync(
                "First paragraph.\n\nSecond #paragraph with a hash.\n\n#hashtag is not a heading",
                maxTokensPerChunk: 100,
                cancellationToken: TestContext.Current.CancellationToken))
            .ToArray();

        Assert.NotEmpty(chunks);
        Assert.All(chunks, chunk => Assert.False(chunk.Metadata?.ContainsKey("sectionPath") ?? false));
    }

    [Fact]
    public async Task ChunkAsync_Headings_KeepCharacterRangesIntoTheInput()
    {
        const string text = "# Title\nBody text here.";

        var chunk = Assert.Single(await new MarkdownAwareChunker().ChunkAsync(text, 100, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(0, Convert.ToInt32(chunk.Metadata!["charStart"]));
        Assert.Equal(text.Length, Convert.ToInt32(chunk.Metadata["charEnd"]));
    }

    [Fact]
    public async Task Chunk_DoesNotSplitInsideASurrogatePair()
    {
        // The leading character shifts every pair to an odd offset, so a split at a multiple of the limit would
        // fall between the two halves of an emoji.
        var text = "a" + string.Concat(Enumerable.Repeat("\U0001F600", 5_000));

        var chunks = (await new MarkdownAwareChunker().ChunkAsync(
                text, maxTokensPerChunk: 100, overlapTokens: 0, cancellationToken: TestContext.Current.CancellationToken))
            .ToArray();

        Assert.True(chunks.Length > 1);
        Assert.All(chunks, chunk =>
        {
            Assert.False(char.IsLowSurrogate(chunk.Content[0]), "chunk starts inside a surrogate pair");
            Assert.False(char.IsHighSurrogate(chunk.Content[^1]), "chunk ends inside a surrogate pair");
        });
    }

    [Fact]
    public async Task MarkdownChunker_HonorsTokenBudgetForOversizedBlocksAndAppliesOverlapWhenItFits()
    {
        var chunker = new MarkdownAwareChunker();
        var chunks = (await chunker.ChunkAsync(
                "alpha beta gamma delta epsilon zeta\n\nsecond paragraph with useful context",
                maxTokensPerChunk: 15,
                overlapTokens: 2,
                cancellationToken: TestContext.Current.CancellationToken))
            .ToArray();

        Assert.True(chunks.Length >= 2);
        Assert.All(chunks, chunk => Assert.True(chunk.TokenCount <= 15));
        Assert.Contains("zeta", chunks[1].Content);
    }

    [Fact]
    public void ChunkingOptions_RejectsInvalidBudgets()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ChunkingOptions { MaxTokensPerChunk = 0 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ChunkingOptions { MaxTokensPerChunk = 10, OverlapTokens = 10 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ChunkingOptions { SemanticBreakpointPercentile = 1.1 }.Validate());
    }
}

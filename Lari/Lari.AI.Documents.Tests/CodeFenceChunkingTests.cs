using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Documents.Chunking;
using Xunit;

namespace Lari.AI.Documents.Tests;

/// <summary>A blank line inside a code fence does not split the code, and a comment line of the code is not a heading.</summary>
public sealed class CodeFenceChunkingTests
{
    [Fact]
    public async Task ACommentAfterABlankLineInsideAFenceIsNotASectionHeading()
    {
        var text = "# Setup\n\nIntro text.\n\n```bash\nfirst=1\n\n# install the tool\nrun --now\n```\n\nAfter the code.";

        var chunks = (await new MarkdownAwareChunker().ChunkAsync(text, 200, 0, TestContext.Current.CancellationToken)).ToList();

        Assert.All(chunks, chunk => Assert.Equal("Setup", chunk.Metadata?["sectionPath"]));
        var code = Assert.Single(chunks, chunk => chunk.Content.Contains("run --now", StringComparison.Ordinal));
        Assert.Contains("first=1\n\n# install the tool", code.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnUnclosedFenceKeepsTheRestOfTheTextTogether()
    {
        var text = "```\nline one\n\n# not a heading\n\nline three";

        var chunks = (await new MarkdownAwareChunker().ChunkAsync(text, 200, 0, TestContext.Current.CancellationToken)).ToList();

        Assert.DoesNotContain(chunks, chunk => chunk.Metadata is { } m && m.ContainsKey("sectionPath"));
    }
}

using Lari.AI.Channels.WhatsApp.Infrastructure;
using Xunit;

namespace Lari.AI.Channels.WhatsApp.Tests.Infrastructure;

public sealed class WhatsAppTextSplitterTests
{
    [Fact]
    public void Split_SingleMessage_WhenWithinLimit()
    {
        const string text = "Hello, this fits in one message.";

        var parts = WhatsAppTextSplitter.Split(text, maxLength: 100);

        Assert.Single(parts);
        Assert.Equal(text, parts[0]);
    }

    [Fact]
    public void Split_NullOrEmpty_ReturnsEmpty()
    {
        Assert.Empty(WhatsAppTextSplitter.Split(null));
        Assert.Empty(WhatsAppTextSplitter.Split(string.Empty));
    }

    [Fact]
    public void Split_BreaksAtParagraphBoundaryWithoutSplittingWords()
    {
        var paragraph = new string('a', 50);
        var text = $"{paragraph}\n{paragraph}\n{paragraph}";

        var parts = WhatsAppTextSplitter.Split(text, maxLength: 120);

        Assert.Equal(2, parts.Count);
        Assert.All(parts, part =>
        {
            Assert.True(part.Length <= 120);
            Assert.All(
                part.Split('\n', StringSplitOptions.RemoveEmptyEntries),
                line => Assert.Equal(50, line.Length));
        });
    }

    [Fact]
    public void Split_BreaksAtWordBoundaryWhenNoNewline()
    {
        var word = new string('b', 80);
        var text = string.Join(' ', Enumerable.Repeat(word, 5));

        var parts = WhatsAppTextSplitter.Split(text, maxLength: 300);

        Assert.True(parts.Count > 1);
        Assert.All(parts, part =>
        {
            Assert.True(part.Length <= 300);
            Assert.All(
                part.Split(' ', StringSplitOptions.RemoveEmptyEntries),
                word => Assert.Equal(80, word.Length));
        });
    }

    [Fact]
    public void Split_ForcesCutAtLimit_WhenSingleWordExceedsLimit()
    {
        var word = new string('c', 500);

        var parts = WhatsAppTextSplitter.Split(word, maxLength: 120);

        Assert.True(parts.Count >= 5);
        Assert.All(parts, part => Assert.True(part.Length <= 120));
    }

    [Fact]
    public void Split_DefaultLimit_IsFourThousand()
    {
        var text = string.Concat(Enumerable.Repeat("x", 5000));

        var parts = WhatsAppTextSplitter.Split(text);

        Assert.True(parts.Count >= 2);
        Assert.All(parts, part => Assert.True(part.Length <= 4000));
    }
}

using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Runtime.Retrieval.EntityExtraction;
using Lari.AI.Runtime.Retrieval.Reranking;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Domain;

public sealed class PromptFormatSeparationTests
{
    [Fact]
    public void TheRerankPrompt_IsTheInstructionsFollowedByTheFormatTheParserReads()
    {
        var prompt = ChatModelReranker.BuildRerankPrompt("q", [new RankedResult("1", "text", 1, "vector", null)], 100);

        Assert.StartsWith(ChatModelReranker.Instructions, prompt);
        Assert.Contains(ChatModelReranker.Format, prompt);
        Assert.DoesNotContain("index:grade", ChatModelReranker.Instructions);
    }

    [Fact]
    public void TheEntityPrompt_KeepsTheAnswerFormatOutOfTheInstructions()
    {
        var prompt = ChatModelEntityExtractor.BuildPrompt(["text"], 5);

        Assert.StartsWith(ChatModelEntityExtractor.Instructions, prompt);
        Assert.Contains("compact JSON", prompt);
        Assert.DoesNotContain("JSON only", ChatModelEntityExtractor.Instructions);
    }
}

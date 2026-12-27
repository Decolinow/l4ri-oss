using Lari.AI.Runtime.Voice;
using Xunit;

namespace Lari.AI.Runtime.Tests.Voice;

public class SentenceSplitterTests
{
    [Theory]
    [InlineData("Olá! Tudo bem? Sim.", new[] { "Olá!", "Tudo bem?", "Sim." })]
    [InlineData("O Sr. Silva e a Dra. Ana chegaram. Ótimo.", new[] { "O Sr. Silva e a Dra. Ana chegaram.", "Ótimo." })]
    [InlineData("Custa R$ 1.500,50 no total. Pague hoje.", new[] { "Custa R$ 1.500,50 no total.", "Pague hoje." })]
    [InlineData("Frutas, pães etc. e tal. Fim.", new[] { "Frutas, pães etc. e tal.", "Fim." })]
    [InlineData("Um item\nOutro item", new[] { "Um item", "Outro item" })]
    [InlineData("... !", new string[0])]
    public void Splits(string text, string[] expected)
        => Assert.Equal(expected, SentenceSplitter.Split(text));

    [Fact]
    public void BreaksALongSentenceWithoutLosingWords()
    {
        var text = string.Join(' ', Enumerable.Repeat("palavra", 100)) + ".";

        var sentences = SentenceSplitter.Split(text);

        Assert.All(sentences, sentence => Assert.True(sentence.Length <= SentenceSplitter.MaxSentenceCharacters));
        Assert.Equal(text, string.Join(' ', sentences));
    }
}

public class SpokenTextCleanerTests
{
    [Fact]
    public void ReplacesWhatCannotBeSpoken()
    {
        var spoken = SpokenTextCleaner.Clean(
            "## Resultado\n**Pronto**, veja [o relatório](https://x.test/r).\n```sh\nrm -rf x\n```\n| a | b |\n|---|---|\n| 1 | 2 |\n- um\n2. dois\nEm https://x.test/y.");

        Assert.Equal(
            "Resultado\nPronto, veja o relatório.\nTem um bloco de código na tela.\nTem uma tabela na tela.\num\ndois\nEm o link na tela.",
            spoken);
    }

    [Theory]
    [InlineData("O pedido 3f2b8c1a-1111-4222-8333-abcdefabcdef saiu.", "O pedido saiu.")]
    [InlineData("A chave sk-proj-Ab12Cd34Ef56Gh78Ij90 vazou.", "A chave vazou.")]
    [InlineData("Use `dotnet test` em arquivo_de_nota.", "Use dotnet test em arquivo_de_nota.")]
    public void LeavesOutIdentifiers(string text, string expected)
        => Assert.Equal(expected, SpokenTextCleaner.Clean(text));
}

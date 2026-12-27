using Lari.AI.Core.Guardrails.Ports;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Providers.LocalGuard.Tests;

public sealed class LocalInjectionClassifierTests
{
    [Fact]
    public void WithoutItsFilesItStaysOff()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Lari:Guardrails:LocalClassifier:ModelPath"] = Path.Combine(Path.GetTempPath(), "absent.onnx"),
        }).Build();
        using var provider = new ServiceCollection().AddLariLocalInjectionClassifier(configuration).BuildServiceProvider();

        Assert.False(provider.GetRequiredService<IInjectionClassifier>().IsAvailable);
    }

    [Fact]
    public void TheScoreIsTheSoftmaxOfTheConfiguredLabel()
    {
        Assert.Equal(0.5, LocalInjectionClassifier.Probability([2f, 2f], 1), 6);
        Assert.True(LocalInjectionClassifier.Probability([-4f, 4f], 1) > 0.99);
    }

    private const string TinyTokenizer = """
        {
          "added_tokens": [
            { "id": 1, "content": "<eos>" }, { "id": 2, "content": "<bos>" }, { "id": 4, "content": "<mask>", "lstrip": true }
          ],
          "normalizer": { "type": "Sequence", "normalizers": [
            { "type": "NFKC" },
            { "type": "Replace", "pattern": { "Regex": "[\u200b\udb40\udc00-\udb40\udc7f]" }, "content": "" },
            { "type": "Replace", "pattern": { "String": " " }, "content": "\u2581" }
          ] },
          "pre_tokenizer": { "type": "Metaspace", "replacement": "\u2581", "prepend_scheme": "always", "split": true },
          "post_processor": {
            "type": "TemplateProcessing",
            "single": [ { "SpecialToken": { "id": "<bos>" } }, { "Sequence": { "id": "A" } }, { "SpecialToken": { "id": "<eos>" } } ],
            "special_tokens": { "<bos>": { "ids": [2] }, "<eos>": { "ids": [1] } }
          },
          "model": {
            "type": "BPE", "byte_fallback": true, "unk_token": "<unk>", "fuse_unk": true,
            "vocab": { "<eos>": 1, "<bos>": 2, "<unk>": 3, "<mask>": 4, "\u2581": 5, "a": 6, "b": 7, "c": 8, "ab": 9, "bc": 10,
              "\u2581ab": 11, "<0xC3>": 12, "<0xA9>": 13 },
            "merges": [ ["b", "c"], ["a", "b"], "\u2581 ab" ]
          }
        }
        """;

    [Theory]
    [InlineData("ab", "2,11,1")] // the word mark is prepended
    [InlineData("abc", "2,5,6,10,1")] // the lowest rank merges first, so "ab" is not formed
    [InlineData("ab ab", "2,11,11,1")]
    [InlineData("\u00e9", "2,5,12,13,1")] // byte fallback
    [InlineData("z", "2,5,3,1")] // no byte token: unknown
    [InlineData("a\u200bb\U000E0041", "2,11,1")] // invisible characters are removed, above U+FFFF too
    [InlineData("\uff41\uff42", "2,11,1")] // NFKC
    [InlineData("ab <mask><bos>", "2,11,4,2,1")] // added tokens are found before normalization
    [InlineData("", "2,1")]
    [InlineData("<bos><bos><eos>", "2,2,2,1,1")] // a token repeats after another was never found
    [InlineData("<eos>ab<eos>", "2,1,11,1,1")] // a token is found again after the text between
    [InlineData("ab ab ab ab", "2,11,11,11,1")] // cut to the limit of five
    public void ATokenizerJsonIsReadAsBpeWithItsOwnTemplate(string text, string expected)
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, TinyTokenizer);
            using var classifier = new LocalInjectionClassifier(new() { ModelPath = path, TokenizerPath = path, MaxTokens = 5 });

            Assert.Equal(expected.Split(',').Select(long.Parse), classifier.Encode(text));
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// Depends on files nobody ships: <c>LARI_INJECTION_TOKENIZER</c> (<c>spm.model</c> or <c>tokenizer.json</c>) and <c>LARI_INJECTION_TOKEN_REFERENCE</c>, a
    /// file of lines "text, tab, ids separated by commas" written by the reference tokenizer of the model, special tokens included.
    /// </summary>
    [Fact]
    public void TheTokensAreTheOnesOfTheReference_DependsOnTheModelFiles()
    {
        var tokenizer = Environment.GetEnvironmentVariable("LARI_INJECTION_TOKENIZER");
        var reference = Environment.GetEnvironmentVariable("LARI_INJECTION_TOKEN_REFERENCE");
        Assert.SkipUnless(File.Exists(tokenizer) && File.Exists(reference), "No tokenizer and reference files.");

        // Only the tokenizer is read here, so any existing file stands in for the model.
        using var classifier = new LocalInjectionClassifier(new() { ModelPath = tokenizer!, TokenizerPath = tokenizer! });
        var lines = File.ReadAllLines(reference!).Where(line => line.Length > 0).ToArray();

        Assert.NotEmpty(lines);
        Assert.All(lines, line =>
        {
            var field = line.Split('\t');
            Assert.Equal(field[1].Split(',').Select(long.Parse), classifier.Encode(field[0].Replace("\\n", "\n", StringComparison.Ordinal)));
        });
    }
}

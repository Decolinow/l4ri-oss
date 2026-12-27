using Lari.AI.Core.Memory.Graph;
using Lari.AI.Runtime.Memory.Graph.Extraction;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Graph;

public sealed class ExtractionHelpersTests
{
    [Theory]
    [InlineData("São Paulo", "sao paulo")]
    [InlineData("Sao Paulo", "sao paulo")]
    [InlineData("  The Anthropic company ", "anthropic company")]
    [InlineData("O Banco do Brasil", "banco do brasil")]
    [InlineData("A", "a")]
    [InlineData("Acme, Inc.", "acme inc")]
    [InlineData("MÜNCHEN", "munchen")]
    [InlineData("it’s – fine", "it s fine")]
    public void Fold_IsAccentCaseAndPunctuationInsensitive_AndDropsOneLeadingArticle(string input, string expected)
        => Assert.Equal(expected, TextFolding.Fold(input));

    [Fact]
    public void FoldWithMap_MapsFoldedCharactersBackToTheOriginal()
    {
        var folded = TextFolding.FoldWithMap("Moro em São  Paulo.");

        Assert.Equal("moro em sao paulo", folded.Text);
        var start = folded.Text.IndexOf("sao paulo", StringComparison.Ordinal);
        Assert.Equal("São  Paulo", "Moro em São  Paulo."[folded.Starts[start]..folded.Ends[start + 8]]);
    }

    [Fact]
    public void ContainsFolded_RequiresTokenBoundaries()
    {
        Assert.True(TextFolding.ContainsFolded("moro em sao paulo", "sao paulo"));
        Assert.False(TextFolding.ContainsFolded("moro em saopaulo", "sao paulo"));
        Assert.False(TextFolding.ContainsFolded("acmegroup", "acme"));
        Assert.True(TextFolding.ContainsFolded("acme group", "acme"));
    }

    [Fact]
    public void EvidenceLocator_FindsAnExactQuote_WithOffsets()
    {
        var content = "Trabalho na Acme Logística desde 2022.";

        var evidence = EvidenceLocator.Find(content, "Acme Logística")!;

        Assert.Equal(GroundingKind.Exact, evidence.Grounding);
        Assert.Equal("Acme Logística", content[evidence.Start..evidence.End]);
        Assert.Equal(evidence.Quote, content[evidence.Start..evidence.End]);
    }

    [Fact]
    public void EvidenceLocator_FindsANormalisedQuote_AndMapsItBackToTheOriginalText()
    {
        var content = "Moro em  São Paulo, perto da “Avenida Paulista”.";

        var accents = EvidenceLocator.Find(content, "moro em sao paulo")!;
        Assert.Equal(GroundingKind.Normalised, accents.Grounding);
        Assert.Equal("Moro em  São Paulo", accents.Quote);
        Assert.Equal(0, accents.Start);

        var quotes = EvidenceLocator.Find(content, "\"Avenida Paulista\"")!;
        Assert.Equal("Avenida Paulista", quotes.Quote);
        Assert.Equal(quotes.Quote, content[quotes.Start..quotes.End]);
    }

    [Fact]
    public void EvidenceLocator_RejectsMissingShortLongAndEmptyQuotes()
    {
        var content = "Trabalho na Acme Logística.";

        Assert.Null(EvidenceLocator.Find(content, "Initech"));
        Assert.Null(EvidenceLocator.Find(content, "Ac"));
        Assert.Null(EvidenceLocator.Find(content, "  "));
        Assert.Null(EvidenceLocator.Find(content, null));
        Assert.Null(EvidenceLocator.Find(content, new string('a', 241)));
        Assert.Null(EvidenceLocator.Find(string.Empty, "Acme"));
    }

    [Fact]
    public void EvidenceLocator_ResolvesARepeatedQuoteToTheOccurrenceThatHoldsTheEndpoints()
    {
        var content = "Maria vive em Porto. Carla trabalha no Porto Seguro e vive em Porto.";

        var first = EvidenceLocator.Find(content, "vive em Porto")!;
        Assert.Equal(content.IndexOf("vive em Porto", StringComparison.Ordinal), first.Start);

        var withEndpoints = EvidenceLocator.Find(content, "Porto", "Carla")!;
        Assert.Equal(first.Start > 0 ? first.Start : 0, content.IndexOf("vive em Porto", StringComparison.Ordinal));
        Assert.Equal("Porto", withEndpoints.Quote);
    }

    [Fact]
    public void EntityId_IncludesTheTypeAndTheOwner()
    {
        var company = EntityResolver.EntityId("t", "u", EntityResolver.CanonicalKey("organization", "Apple"));
        var fruit = EntityResolver.EntityId("t", "u", EntityResolver.CanonicalKey("product", "apple"));
        var otherUser = EntityResolver.EntityId("t", "v", EntityResolver.CanonicalKey("organization", "Apple"));
        var otherTenant = EntityResolver.EntityId("t2", "u", EntityResolver.CanonicalKey("organization", "Apple"));
        var sameSurface = EntityResolver.EntityId("t", "u", EntityResolver.CanonicalKey("organization", "the apple"));

        Assert.StartsWith("ent_", company);
        Assert.Equal(24, company.Length);
        Assert.Equal(company, sameSurface);
        Assert.Equal(4, new[] { company, fruit, otherUser, otherTenant }.Distinct().Count());
        Assert.Equal(company, EntityResolver.EntityId("t", "u", EntityResolver.CanonicalKey("organization", "Apple")));
    }

    [Theory]
    [InlineData("Trabalho na Acme Logística (Acme).", "Acme Logística", "Acme", true)]
    [InlineData("Ana Souza, also known as Aninha, mora no Porto.", "Ana Souza", "Aninha", true)]
    [InlineData("Ana Souza, também conhecida como Aninha.", "Ana Souza", "Aninha", true)]
    [InlineData("Meu time na Acme (tbm conhecida como Acme Log) usa Kubernetes.", "Acme", "Acme Log", true)]
    [InlineData("Conheço a Ana e a Ana Souza.", "Ana Souza", "Ana", false)]
    [InlineData("São Paulo and SP are different here.", "São Paulo", "SP", false)]
    public void StatesAlias_OnlyWhenTheMemoryStatesIt(string content, string a, string b, bool expected)
        => Assert.Equal(expected, EntityResolver.StatesAlias(content, a, b));

    [Fact]
    public void PossiblySameScore_HintsButNeverForDifferentTypesOrTheSameKey()
    {
        Assert.NotNull(EntityResolver.PossiblySameScore("person:ana", "person:ana souza"));
        Assert.NotNull(EntityResolver.PossiblySameScore("organization:acme logistica", "organization:acme logistcia"));
        Assert.Null(EntityResolver.PossiblySameScore("person:ana", "organization:ana souza"));
        Assert.Null(EntityResolver.PossiblySameScore("person:ana", "person:ana"));
        Assert.Null(EntityResolver.PossiblySameScore("person:ana", "person:carla"));
    }

    [Fact]
    public void RelationId_DependsOnPolarity()
        => Assert.NotEqual(
            EntityResolver.RelationId("m", "user", "uses", "e", RelationPolarity.Affirmed),
            EntityResolver.RelationId("m", "user", "uses", "e", RelationPolarity.Negated));

    [Fact]
    public void Parse_AcceptsTheSchemaAndOneWrappingFence()
    {
        const string json = """
            {"schemaVersion":1,"entities":[{"ref":"e1","name":"Acme","type":"organization","quote":"Acme","confidence":0.9}],
             "relations":[{"source":"user","type":"works_at","target":"e1","quote":"Trabalho na Acme","confidence":0.8,"polarity":"affirmed","modality":"actual"}]}
            """;

        var plain = MemoryGraphAnswerSchema.Parse(json, MemoryGraphVocabulary.BuiltIn, 12, 12);
        var fenced = MemoryGraphAnswerSchema.Parse("```json\n" + json + "\n```", MemoryGraphVocabulary.BuiltIn, 12, 12);

        Assert.Single(plain.Entities);
        Assert.Single(plain.Relations);
        Assert.Equal(plain.Entities, fenced.Entities);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Sure! Here is the graph: {\"schemaVersion\":1,\"entities\":[],\"relations\":[]}")]
    [InlineData("{\"schemaVersion\":1,\"entities\":[],\"relations\":[],}")]
    [InlineData("{\"schemaVersion\":2,\"entities\":[],\"relations\":[]}")]
    [InlineData("{\"schemaVersion\":1,\"entities\":[],\"relations\":[],\"notes\":\"x\"}")]
    [InlineData("{\"schemaVersion\":1,\"entities\":[{\"ref\":\"e1\",\"name\":\"A\",\"type\":\"person\",\"quote\":\"Ana\",\"confidence\":2}],\"relations\":[]}")]
    [InlineData("{\"schemaVersion\":1,\"entities\":[{\"ref\":\"x1\",\"name\":\"A\",\"type\":\"person\",\"quote\":\"Ana\",\"confidence\":1}],\"relations\":[]}")]
    [InlineData("{\"schemaVersion\":1,\"entities\":[{\"ref\":\"e1\",\"name\":\"A\",\"type\":\"person\",\"quote\":\"Ana\",\"confidence\":1,\"extra\":1}],\"relations\":[]}")]
    [InlineData("{\"schemaVersion\":1,\"entities\":[],\"relations\":[{\"source\":\"user\",\"type\":\"uses\",\"target\":\"e1\",\"quote\":\"q q q\",\"confidence\":1,\"polarity\":\"maybe\",\"modality\":\"actual\"}]}")]
    [InlineData("{\"entities\":[],\"relations\":[]}")]
    [InlineData("[1,2]")]
    public void Parse_RejectsAnythingThatIsNotOneValidDocument_WithNoSalvage(string answer)
    {
        var exception = Assert.Throws<MemoryGraphExtractionException>(
            () => MemoryGraphAnswerSchema.Parse(answer, MemoryGraphVocabulary.BuiltIn, 12, 12));

        Assert.Equal(MemoryGraphErrorCodes.InvalidAnswer, exception.Code);
        Assert.DoesNotContain("Ana", exception.Message);
    }

    [Fact]
    public void Parse_RejectsMoreItemsThanTheCap()
    {
        var entities = string.Join(",", Enumerable.Range(1, 3).Select(i => $"{{\"ref\":\"e{i}\",\"name\":\"N{i}\",\"type\":\"person\",\"quote\":\"Name {i}\",\"confidence\":0.9}}"));

        Assert.Throws<MemoryGraphExtractionException>(
            () => MemoryGraphAnswerSchema.Parse($"{{\"schemaVersion\":1,\"entities\":[{entities}],\"relations\":[]}}", MemoryGraphVocabulary.BuiltIn, 2, 12));
    }

    [Fact]
    public void Parse_CanCutToTheCapsInsteadOfRefusing_AndSaysHowMuchWasCut()
    {
        var entities = string.Join(",", Enumerable.Range(1, 5).Select(i => $"{{\"ref\":\"e{i}\",\"name\":\"N{i}\",\"type\":\"person\",\"quote\":\"Name {i}\",\"confidence\":0.9}}"));

        var raw = MemoryGraphAnswerSchema.Parse($"{{\"schemaVersion\":1,\"entities\":[{entities}],\"relations\":[]}}", MemoryGraphVocabulary.BuiltIn, 2, 12, tolerateOverflow: true);

        Assert.Equal(2, raw.Entities.Count);
        Assert.Equal(3, raw.Overflow);
        Assert.Equal(5, raw.Written);
        Assert.Equal("e2", raw.Entities[1].Ref);
    }

    [Fact]
    public void ContentParts_SplitsIntoRunsOfWholeSentencesAndMergesWithoutSharedRefs()
    {
        const string memory = "Alpha one. Beta two. Gamma three. Delta four.";

        var parts = ContentParts.Split(memory, 2);

        Assert.Equal(2, parts.Count);
        Assert.All(parts, part => Assert.Contains(part, memory, StringComparison.Ordinal));
        Assert.Equal(memory, string.Join(" ", parts));
        Assert.Empty(ContentParts.Split("One sentence only.", 3));
        Assert.Equal(2, ContentParts.PartsFor(13, 12));
        Assert.Equal(ContentParts.MaximumParts, ContentParts.PartsFor(500, 12));

        var left = new RawExtraction([new RawEntity("e1", "A", "person", "A", 0.9)], [new RawRelation("user", "knows", "e1", "q", 0.9, "affirmed", "actual")], 1, 0);
        var merged = ContentParts.Merge([left, left]);
        Assert.Equal(2, merged.Entities.Select(entity => entity.Ref).Distinct().Count());
        Assert.Equal(2, merged.Relations.Select(relation => relation.Target).Distinct().Count());
        Assert.All(merged.Relations, relation => Assert.Equal("user", relation.Source));
        Assert.Equal(2, merged.DroppedEntityType);
        Assert.Equal(2, merged.Parts);
    }

    [Theory]
    [InlineData("projeto Zephyr", "project", "Zephyr")]
    [InlineData("Project Zephyr", "project", "Zephyr")]
    [InlineData("evento PyDay", "event", "PyDay")]
    [InlineData("projeto zephyr", "project", "projeto zephyr")]
    [InlineData("Project X", "project", "Project X")]
    [InlineData("projeto Zephyr", "organization", "projeto Zephyr")]
    [InlineData("Zephyr", "project", "Zephyr")]
    public void StripTypeWord_RemovesTheLeadingWordThatSaysWhatAProjectOrEventIs(string name, string type, string expected)
        => Assert.Equal(expected, ExtractionPipeline.StripTypeWord(name, type));

    [Fact]
    public void Parse_DropsATypeOutsideTheVocabularyAndCountsIt()
    {
        const string json = """
            {"schemaVersion":1,"entities":[{"ref":"e1","name":"Freedom","type":"concept","quote":"Freedom","confidence":0.9},
              {"ref":"e2","name":"Acme","type":"organization","quote":"Acme","confidence":0.9}],
             "relations":[{"source":"user","type":"admires","target":"e2","quote":"Acme","confidence":0.8,"polarity":"affirmed","modality":"actual"}]}
            """;

        var raw = MemoryGraphAnswerSchema.Parse(json, MemoryGraphVocabulary.BuiltIn, 12, 12);

        Assert.Equal(["e2"], raw.Entities.Select(entity => entity.Ref));
        Assert.Equal(1, raw.DroppedEntityType);
        Assert.Equal(1, raw.DroppedRelationType);
        Assert.Empty(raw.Relations);
    }

    [Fact]
    public void Schema_IsGeneratedFromTheVocabulary()
    {
        var extended = MemoryGraphVocabulary.Extend(["pet"], [new MemoryGraphRelationType("adopted", ["user"], ["pet"], false, true)]);

        var text = MemoryGraphAnswerSchema.BuildSchemaText(extended, 12, 12);

        Assert.Contains("\"pet\"", text);
        Assert.Contains("\"adopted\"", text);
        Assert.DoesNotContain("\"concept\"", text);
        Assert.Contains("\"additionalProperties\":false", text);
    }

    [Theory]
    [InlineData("We run Postgres (the PostgreSQL 17 image).", "Postgres", "PostgreSQL", "Postgres")]
    [InlineData("We run Postgres (the PostgreSQL 17 image).", "PostgreSQL", "PostgreSQL", "Postgres")]
    [InlineData("I flew from NYC; New York was cold.", "NYC", "New York", "NYC")]
    [InlineData("We run Postgres.", "Postgres", "Postgres", null)]
    [InlineData("The JSON file is written in JS.", "JS", "JS", null)]
    [InlineData("Mongolia and MongoDB.", "MongoDB", "MongoDB", null)]
    public void PreferredSpelling_PicksOneNameOnlyWhenTheMemoryWritesBoth(string content, string name, string expected, string? alias)
        => Assert.Equal((expected, alias), EntityResolver.PreferredSpelling(content, name));
}

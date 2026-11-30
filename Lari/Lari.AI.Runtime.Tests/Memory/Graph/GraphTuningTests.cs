using Lari.AI.Core.Memory.Graph;
using Lari.AI.Runtime.Memory.Graph.Extraction;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Graph;

/// <summary>
/// Scripted-model cases for the changes made after the first real-model evaluation of the memory graph. Every text is a memory of the
/// golden corpus as the real run saw it; the scripted answers are a reconstruction of what the model returned (the per-item file keeps
/// only what was persisted and the drop counters, and each reconstruction reproduces the drop counters of its item). They check what
/// the code does with such an answer, never what a model would say.
/// </summary>
public sealed class GraphTuningTests
{
    private static RawEntity Entity(string reference, string name, string type, string? quote = null) => new(reference, name, type, quote ?? name, 0.95);

    private static RawRelation Relation(string source, string type, string target, string quote, string modality = "actual", string polarity = "affirmed")
        => new(source, type, target, quote, 0.9, polarity, modality);

    private static MemoryGraphExtraction Run(string content, RawEntity[] entities, params RawRelation[] relations)
        => ExtractionPipeline.Run(
            new MemoryGraphExtractionRequest("t1", "u1", "m1", content),
            new RawExtraction(entities, relations, 0, 0),
            MemoryGraphVocabulary.BuiltIn,
            0.5,
            12,
            new ExtractionStats());

    // ---- short and lowercase names (abbreviation items) ----

    [Theory]
    [InlineData("Uso k8s e PG em produção.", "Uso k8s e PG em produção")]
    [InlineData("I run k8s and PG in prod.", "I run k8s and PG in prod")]
    public void AnAbbreviationAsWritten_IsKeptWithItsRelations(string content, string quote)
    {
        var result = Run(
            content,
            [Entity("e1", "k8s", "technology"), Entity("e2", "PG", "technology")],
            Relation("user", "uses", "e1", quote),
            Relation("user", "uses", "e2", quote));

        Assert.Equal(["PG", "k8s"], result.Entities.Select(entity => entity.Name).Order(StringComparer.Ordinal));
        Assert.Equal(2, result.Relations.Count);
        Assert.Equal(0, result.Stats.DroppedUngrounded);
        Assert.Equal(0, result.Stats.DroppedType);
    }

    [Theory]
    [InlineData("Trabalho na Acme Log. e moro em BH.", "Acme Log.", "BH", "Trabalho na Acme Log.", "moro em BH")]
    [InlineData("I work at Aurora Energy Company (AEC) and live in NJ.", "Aurora Energy Company", "NJ", "I work at Aurora Energy Company", "live in NJ")]
    public void ATwoLetterPlaceQuotedByItsName_IsGroundedAsAWholeToken(string content, string organization, string place, string workQuote, string liveQuote)
    {
        var result = Run(
            content,
            [Entity("e1", organization, "organization"), Entity("e2", place, "place")],
            Relation("user", "works_at", "e1", workQuote),
            Relation("user", "lives_in", "e2", liveQuote));

        Assert.Contains(result.Entities, entity => entity.Name == place);
        Assert.Equal(2, result.Relations.Count);
        Assert.Equal(0, result.Stats.DroppedUngrounded);
    }

    [Fact]
    public void ATwoLetterNameThatIsOnlyPartOfAWord_OrInTheOtherCase_IsNotGrounded()
    {
        Assert.Null(EvidenceLocator.FindName("Fiz o UPGRADE ontem.", "PG", "PG"));
        Assert.Null(EvidenceLocator.FindName("Uso pg e docker.", "PG", "PG"));
        Assert.Null(EvidenceLocator.FindName("Moro em BH-2.", "()", "()"));
        Assert.Null(EvidenceLocator.Find("Uso PG em produção.", "PG"));
        var evidence = EvidenceLocator.FindName("Uso PG em produção.", "PG", "PG")!;
        Assert.Equal(("PG", 4, 6), (evidence.Quote, evidence.Start, evidence.End));
    }

    [Fact]
    public void AnEntityNameWithAStatedAliasInParentheses_IsSplitIntoTheNameAndItsAlias()
    {
        var content = "Trabalho na Companhia Aurora de Energia (CAE) e moro no RJ.";

        var result = Run(
            content,
            [Entity("e1", "Companhia Aurora de Energia (CAE)", "organization", "Companhia Aurora de Energia (CAE)"), Entity("e2", "RJ", "place")],
            Relation("user", "works_at", "e1", "Trabalho na Companhia Aurora de Energia (CAE)"),
            Relation("user", "lives_in", "e2", "moro no RJ"));

        var organization = Assert.Single(result.Entities, entity => entity.Type == "organization");
        Assert.Equal("Companhia Aurora de Energia", organization.Name);
        Assert.Equal(["CAE"], organization.Aliases);
        Assert.Equal(2, result.Relations.Count);
    }

    [Fact]
    public void AParentheticalThatTheMemoryDoesNotStateAsAnAlias_IsNotSplit()
    {
        var result = Run(
            "Trabalho na Acme Logística e uso Python.",
            [Entity("e1", "Acme Logística (Python)", "organization", "Acme Logística")],
            []);

        Assert.Empty(result.Entities);
    }

    // ---- names the memory uses for one entity ----

    [Fact]
    public void ARelationQuotedWithTheAliasOfItsEntity_IsKept()
    {
        // The entities "NYC" and "New York" are merged by the alias the memory states; the quote of the relation holds only "NYC".
        var content = "I work at Stripe, live in NYC (New York), and use VSCode.";

        var result = Run(
            content,
            [Entity("e1", "NYC", "place"), Entity("e2", "New York", "place")],
            Relation("user", "lives_in", "e1", "live in NYC"));

        var place = Assert.Single(result.Entities);
        Assert.Equal("New York", place.Name);
        Assert.Contains("NYC", place.Aliases);
        Assert.Equal(place.Id, Assert.Single(result.Relations).TargetId);
        Assert.Equal(0, result.Stats.DroppedUngrounded);
    }

    [Fact]
    public void AliasesInParentheses_KeepTheRelationsQuotedWithEitherName()
    {
        var content = "Uso o Postgres (PostgreSQL) e o VS Code (Visual Studio Code).";

        var result = Run(
            content,
            [
                Entity("e1", "Postgres", "technology"),
                Entity("e2", "PostgreSQL", "technology"),
                Entity("e3", "VS Code", "technology"),
                Entity("e4", "Visual Studio Code", "technology")
            ],
            Relation("user", "uses", "e1", "Uso o Postgres"),
            Relation("user", "uses", "e3", "o VS Code"));

        Assert.Equal(2, result.Entities.Count);
        Assert.Equal(2, result.Relations.Count);
        Assert.Equal(0, result.Stats.DroppedUngrounded);
    }

    // ---- a quote that leaves out one name of the relation ----

    [Theory]
    [InlineData("O projeto Aurora faz parte da Acme Logística e foi criado por Carlos Mendes.", "Aurora", "project", "Carlos Mendes", "person", "created_by", "foi criado por Carlos Mendes", "Aurora faz parte da Acme Logística e foi criado por Carlos Mendes")]
    [InlineData("O projeto Atlas foi criado pela Initech e usa Kafka.", "Atlas", "project", "Kafka", "technology", "uses", "e usa Kafka", "Atlas foi criado pela Initech e usa Kafka")]
    [InlineData("The Atlas project was created by Initech and it uses Kafka.", "Atlas", "project", "Kafka", "technology", "uses", "it uses Kafka", "Atlas project was created by Initech and it uses Kafka")]
    [InlineData("My manager Robert works at Globex and uses Excel.", "Robert", "person", "Excel", "product", "uses", "uses Excel", "Robert works at Globex and uses Excel")]
    [InlineData("Conheci a Ana Souza ontem e a Ana mora em Santos.", "Ana Souza", "person", "Santos", "place", "lives_in", "a Ana mora em Santos", "Ana Souza ontem e a Ana mora em Santos")]
    public void ARelationQuoteThatLeavesOutTheSubject_IsWidenedToTheStretchThatHoldsIt(
        string content, string subject, string subjectType, string target, string targetType, string type, string quote, string expectedEvidence)
    {
        var entities = new List<RawEntity> { Entity("e1", subject, subjectType), Entity("e2", target, targetType) };
        foreach (var other in new[] { ("Acme Logística", "organization"), ("Initech", "organization"), ("Globex", "organization") }.Where(pair => content.Contains(pair.Item1, StringComparison.Ordinal)))
        {
            entities.Add(Entity($"e{entities.Count + 1}", other.Item1, other.Item2));
        }

        var result = Run(content, [.. entities], Relation("e1", type, "e2", quote));

        var relation = Assert.Single(result.Relations);
        Assert.Equal(expectedEvidence, relation.Evidence.Quote);
        Assert.Equal(content[relation.Evidence.Start..relation.Evidence.End], relation.Evidence.Quote);
        Assert.Equal(GroundingKind.Normalised, relation.Evidence.Grounding);
        Assert.Equal(0, result.Stats.DroppedUngrounded);
    }

    [Theory]
    [InlineData("A Acme Logística fica em Campinas e o Carlos Mendes trabalha lá.", "Carlos Mendes", "person", "Acme Logística", "organization", "works_at", "o Carlos Mendes trabalha lá", "Acme Logística fica em Campinas e o Carlos Mendes trabalha lá")]
    [InlineData("Initech is based in Austin and Sarah Lin works there.", "Sarah Lin", "person", "Initech", "organization", "works_at", "Sarah Lin works there", "Initech is based in Austin and Sarah Lin works there")]
    [InlineData("Minha irmã Carla mora no Porto.", "Carla", "person", "Porto", "place", "lives_in", "mora no Porto", "Carla mora no Porto")]
    public void ARelationQuoteThatLeavesOutTheObject_IsWidenedToTheStretchThatHoldsIt(
        string content, string subject, string subjectType, string target, string targetType, string type, string quote, string expectedEvidence)
    {
        var entities = new List<RawEntity> { Entity("e1", subject, subjectType), Entity("e2", target, targetType) };
        foreach (var other in new[] { ("Campinas", "place"), ("Austin", "place") }.Where(pair => content.Contains(pair.Item1, StringComparison.Ordinal)))
        {
            entities.Add(Entity($"e{entities.Count + 1}", other.Item1, other.Item2));
        }

        var result = Run(content, [.. entities], Relation("e1", type, "e2", quote));

        Assert.Equal(expectedEvidence, Assert.Single(result.Relations).Evidence.Quote);
    }

    [Fact]
    public void ANamedRelativeWhoseNameIsNotInTheQuote_IsStillRelatedToTheUser()
    {
        var content = "Minha irmã Carla mora no Porto.";

        var result = Run(
            content,
            [Entity("e1", "Carla", "person"), Entity("e2", "Porto", "place")],
            Relation("user", "family_of", "e1", "Minha irmã"),
            Relation("e1", "lives_in", "e2", "Carla mora no Porto"));

        Assert.Equal(2, result.Relations.Count);
        Assert.Contains(result.Relations, relation => relation.Type == "family_of" && relation.Evidence.Quote == "Minha irmã Carla");
    }

    [Fact]
    public void TheWideningIsRefused_WhenTwoEntitiesOfTheTypeOfTheMissingNameStandInTheSentence()
    {
        var content = "O projeto Aurora faz parte da Acme e o projeto Orion foi criado por Carlos Mendes.";

        var result = Run(
            content,
            [Entity("e1", "Aurora", "project"), Entity("e2", "Orion", "project"), Entity("e3", "Carlos Mendes", "person"), Entity("e4", "Acme", "organization")],
            Relation("e1", "created_by", "e3", "foi criado por Carlos Mendes"));

        Assert.Empty(result.Relations);
        Assert.Equal(1, result.Stats.DroppedUngrounded);
    }

    [Fact]
    public void TheWideningIsRefused_WhenTheQuoteHoldsAnotherEntityThatCouldPlayTheMissingRole()
    {
        // "Pedro uses Docker" quoted as "a Acme usa Docker": the model meant the organization, so Pedro is not fetched from the sentence.
        var content = "O Pedro mora em Lisboa e a Acme usa Docker.";

        var result = Run(
            content,
            [Entity("e1", "Pedro", "person"), Entity("e2", "Docker", "technology"), Entity("e3", "Acme", "organization"), Entity("e4", "Lisboa", "place")],
            Relation("e1", "uses", "e2", "a Acme usa Docker"));

        Assert.Empty(result.Relations);
        Assert.Equal(1, result.Stats.DroppedUngrounded);
    }

    [Fact]
    public void TheWideningNeverCrossesASentence_OrTheLengthOfAQuote()
    {
        var crossing = Run(
            "Meu irmão Pedro mora em Lisboa. Ele usa Docker.",
            [Entity("e1", "Pedro", "person"), Entity("e2", "Docker", "technology"), Entity("e3", "Lisboa", "place")],
            Relation("e1", "uses", "e2", "Ele usa Docker"));
        Assert.Empty(crossing.Relations);

        var padding = string.Concat(Enumerable.Repeat("bem ", 70));
        var far = Run(
            $"O Pedro {padding}usa Docker.",
            [Entity("e1", "Pedro", "person"), Entity("e2", "Docker", "technology")],
            Relation("e1", "uses", "e2", "usa Docker"));
        Assert.Empty(far.Relations);
    }

    [Fact]
    public void AWidenedEvidence_StillMeetsTheStatementGuards()
    {
        // The hedge stands before the subject, outside the quote the model gave; the widened evidence reaches it.
        var content = "Talvez o Atlas tenha sido criado pela Initech e use Kafka.";

        var result = Run(
            content,
            [Entity("e1", "Atlas", "project"), Entity("e2", "Kafka", "technology"), Entity("e3", "Initech", "organization")],
            Relation("e1", "uses", "e2", "use Kafka"));

        Assert.Empty(result.Relations);
        Assert.DoesNotContain(result.Entities, entity => entity.Name == "Atlas");
        Assert.True(result.Stats.DroppedHypothetical >= 1);
    }

    [Fact]
    public void AFirstPersonRelationAboutAnotherPerson_IsStillDroppedAfterTheWidening()
    {
        // The model states a fact of Tom as a fact of the user: the guard against that still applies.
        var content = "My brother Tom lives in Dublin and uses Terraform.";

        var result = Run(
            content,
            [Entity("e1", "Tom", "person"), Entity("e2", "Dublin", "place"), Entity("e3", "Terraform", "technology")],
            Relation("user", "uses", "e3", "Tom lives in Dublin and uses Terraform"),
            Relation("e1", "uses", "e3", "uses Terraform"));

        var relation = Assert.Single(result.Relations);
        Assert.NotEqual(MemoryGraphVocabulary.UserSubject, relation.SourceId);
        Assert.Equal(1, result.Stats.DroppedIncompatible);
    }

    // ---- statements that are not facts: entities of them are not kept either ----

    [Theory]
    [InlineData("Piada do dia: meu gato é o verdadeiro CEO da Initech.", "Initech", "organization")]
    [InlineData("Joke of the day: my cat is the real CEO of Initech.", "Initech", "organization")]
    [InlineData("Disseram que a Globex vai abrir um escritório em Lisboa.", "Globex", "organization")]
    [InlineData("I heard that Globex is going to open an office in Lisbon.", "Globex", "organization")]
    [InlineData("Vou aprender Rust nos próximos meses.", "Rust", "technology")]
    [InlineData("I am going to learn Rust over the next few months.", "Rust", "technology")]
    [InlineData("Se eu me mudar para Berlim, vou levar o gato.", "Berlim", "place")]
    [InlineData("Imagine I worked at Hooli and used Rust all day.", "Hooli", "organization")]
    public void AnEntityNamedOnlyInAJokeAPlanAHypothesisOrHearsay_IsNotKept(string content, string name, string type)
    {
        var result = Run(content, [Entity("e1", name, type)]);

        Assert.Empty(result.Entities);
        Assert.Equal(1, result.Stats.DroppedHypothetical);
    }

    [Fact]
    public void AnEntityStatedPlainlyIsKept_NextToOneOfAPlan()
    {
        var result = Run(
            "Moro em Lisboa e talvez compre uma casa em Cascais.",
            [Entity("e1", "Lisboa", "place"), Entity("e2", "Cascais", "place")],
            Relation("user", "lives_in", "e1", "Moro em Lisboa"));

        Assert.Equal(["Lisboa"], result.Entities.Select(entity => entity.Name));
        Assert.Single(result.Relations);
    }

    [Theory]
    [InlineData("Moro perto da Ponte JK e trabalho em Brasília.", "trabalho em Brasília")]
    [InlineData("No kidding, I work in Brasília.", "I work in Brasília")]
    [InlineData("Sem sarcasmo, trabalho em Brasília.", "trabalho em Brasília")]
    [InlineData("Moro a dez minutos daqui a Brasília.", "Moro a dez minutos daqui a Brasília")]
    public void WordsThatLookLikeAJokeOrAPlanMarkerButAreNot_DropNothing(string content, string quote)
    {
        var result = Run(content, [Entity("e1", "Brasília", "place")], Relation("user", "lives_in", "e1", quote));

        Assert.Single(result.Entities);
        Assert.Single(result.Relations);
    }

    [Theory]
    [InlineData("Piada à parte, moro em Lisboa.", "Moro em Lisboa")]
    [InlineData("Joke aside, I live in Lisbon.", "I live in Lisbon")]
    public void JokesAside_IsNotAJoke(string content, string quote)
    {
        var place = content.Contains("Lisboa", StringComparison.Ordinal) ? "Lisboa" : "Lisbon";

        var result = Run(content, [Entity("e1", place, "place")], Relation("user", "lives_in", "e1", quote));

        Assert.Single(result.Entities);
        Assert.Single(result.Relations);
    }

    [Theory]
    [InlineData("Uso k8s")]
    [InlineData("Uso s3")]
    [InlineData("Uso i18n")]
    public void ALowercaseTokenThatMixesLettersAndDigits_IsAName(string content)
    {
        var name = content[4..];

        var result = Run(content, [Entity("e1", name, "technology")], Relation("user", "uses", "e1", content));

        Assert.Equal(name, Assert.Single(result.Entities).Name);
    }
}

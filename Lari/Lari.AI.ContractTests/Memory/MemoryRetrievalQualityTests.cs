using System.Globalization;
using System.Text;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Graph;
using Lari.AI.Runtime.Memory.Application;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Lari.AI.Runtime.Memory.Ranking;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.VectorStorage.InMemory.Storage;
using Xunit;

namespace Lari.AI.ContractTests.Memory;

/// <summary>
/// An offline, deterministic measurement of the memory search pipeline: a corpus and queries in Brazilian Portuguese and in English,
/// both tiers (the in-memory full-text tier and the vector tier over <see cref="BagOfWordsEmbeddingGenerator"/>), every ranking
/// strategy, and precision@k, recall@k and MRR per strategy and language, printed as a table.
/// <para>
/// The bag-of-words embedding hashes words into 64 buckets, so it measures the pipeline (pool, fusion, importance, graph boost, cut),
/// not the quality of a real embedding model. The bounds asserted here are lower bounds that hold for this deterministic setup;
/// they say nothing about a real provider. Floors for a real embedding model and a real reranker need a run against that provider.
/// The graph row uses a fake graph recall that links three of the queries to their memory: it shows the effect of the boost, not
/// the quality of a graph extraction.
/// </para>
/// </summary>
public sealed class MemoryRetrievalQualityTests(Xunit.ITestOutputHelper output)
{
    private const int K = 3;
    private const string Tenant = "tenant-quality";
    private const string User = "user-quality";

    private sealed record Fact(string Key, string Content, int Importance);

    private sealed record Question(string Text, string[] Relevant, string[]? GraphLinks = null);

    private sealed record Corpus(string Language, Fact[] Facts, Question[] Questions);

    private static readonly Corpus Portuguese = new(
        "pt-BR",
        [
            new("cafe", "O usuário prefere café sem açúcar pela manhã", 3),
            new("idioma", "O usuário prefere respostas em português do Brasil", 5),
            new("cachorro", "O cachorro do usuário se chama Thor e tem três anos", 3),
            new("alergia", "O usuário tem alergia a amendoim e frutos do mar", 5),
            new("trabalho", "O usuário trabalha como engenheiro de software em Curitiba", 4),
            new("viagem", "O usuário planeja viajar para Lisboa em março", 2),
            new("esporte", "O usuário joga futebol toda quarta-feira à noite", 2),
            new("projeto", "O projeto principal do usuário usa C# e banco de dados PostgreSQL", 4),
            new("reuniao", "As reuniões semanais da equipe acontecem na segunda-feira às nove horas", 3),
            new("musica", "O usuário gosta de ouvir música clássica enquanto trabalha", 2),
            new("aniversario", "O aniversário da esposa do usuário é no dia doze de maio", 4),
            new("carro", "O usuário dirige um carro elétrico azul", 2),
        ],
        [
            new("bebida preferida pela manhã com café", ["cafe"]),
            new("em qual idioma responder português do Brasil", ["idioma"]),
            new("qual o nome do cachorro", ["cachorro"], GraphLinks: ["cachorro"]),
            new("alergia a alimentos como amendoim", ["alergia"]),
            new("onde o engenheiro trabalha em Curitiba", ["trabalho"]),
            new("banco de dados do projeto", ["projeto"], GraphLinks: ["projeto"]),
            new("quando acontecem as reuniões da equipe", ["reuniao"]),
            new("aniversário da esposa", ["aniversario"], GraphLinks: ["aniversario"]),
            new("música enquanto trabalha", ["musica"]),
            new("viagem para Lisboa", ["viagem"]),
        ]);

    private static readonly Corpus English = new(
        "en",
        [
            new("coffee", "The user prefers black coffee without sugar in the morning", 3),
            new("language", "The user prefers answers in plain English with short sentences", 5),
            new("dog", "The dog of the user is called Rex and is three years old", 3),
            new("allergy", "The user is allergic to peanuts and shellfish", 5),
            new("job", "The user works as a software engineer in Seattle", 4),
            new("trip", "The user plans to travel to Lisbon in March", 2),
            new("sport", "The user plays soccer every Wednesday evening", 2),
            new("project", "The main project of the user uses C# and a PostgreSQL database", 4),
            new("meeting", "The weekly team meetings take place on Monday at nine", 3),
            new("music", "The user likes to listen to classical music while working", 2),
            new("birthday", "The wife of the user has her birthday on the twelfth of May", 4),
            new("car", "The user drives a blue electric car", 2),
        ],
        [
            new("favourite drink in the morning with coffee", ["coffee"]),
            new("which language should the answers use", ["language"]),
            new("what is the name of the dog", ["dog"], GraphLinks: ["dog"]),
            new("food allergy peanuts", ["allergy"]),
            new("where does the engineer work in Seattle", ["job"]),
            new("database of the project", ["project"], GraphLinks: ["project"]),
            new("when are the team meetings", ["meeting"]),
            new("birthday of the wife", ["birthday"], GraphLinks: ["birthday"]),
            new("music while working", ["music"]),
            new("trip to Lisbon", ["trip"]),
        ]);

    private sealed record Row(string Language, string Strategy, double PrecisionAtK, double RecallAtK, double Mrr);

    public static TheoryData<string> Languages => new() { "pt-BR", "en" };

    [Theory]
    [MemberData(nameof(Languages))]
    public async Task EveryStrategy_FindsTheRightMemoryWithTheDeterministicEmbedding(string language)
    {
        var corpus = language == "pt-BR" ? Portuguese : English;
        var rows = new List<Row>();
        foreach (var strategy in Enum.GetValues<MemoryRankingStrategyKind>())
        {
            rows.Add(await MeasureAsync(corpus, strategy));
        }

        Print(rows);
        foreach (var row in rows)
        {
            // Lower bounds for the deterministic embedding. A full-text tier that matches the content words puts the memory
            // in the first places for these queries, whatever the strategy, so a drop below them is a regression of the pipeline.
            Assert.True(row.RecallAtK >= 0.9, $"{row.Language} {row.Strategy}: recall@{K} was {row.RecallAtK:0.00}");
            Assert.True(row.Mrr >= 0.8, $"{row.Language} {row.Strategy}: MRR was {row.Mrr:0.00}");
            Assert.True(row.PrecisionAtK >= 0.3, $"{row.Language} {row.Strategy}: precision@{K} was {row.PrecisionAtK:0.00}");
        }
    }

    [Fact]
    public async Task TheGraphBoost_NeverLowersTheQualityOfTheBaseRanking()
    {
        foreach (var corpus in new[] { Portuguese, English })
        {
            var baseline = await MeasureAsync(corpus, MemoryRankingStrategyKind.ScoreMerge);
            var boosted = await MeasureAsync(corpus, MemoryRankingStrategyKind.GraphBoosted);

            Assert.True(boosted.Mrr >= baseline.Mrr - 1e-9, $"{corpus.Language}: graph boosted MRR {boosted.Mrr:0.00} < base {baseline.Mrr:0.00}");
            Assert.True(boosted.RecallAtK >= baseline.RecallAtK - 1e-9, $"{corpus.Language}: graph boosted recall {boosted.RecallAtK:0.00} < base {baseline.RecallAtK:0.00}");
        }
    }

    [Fact]
    public async Task WithoutAGraphRecall_GraphBoostedDegradesToScoreMerge()
    {
        foreach (var corpus in new[] { Portuguese, English })
        {
            var baseline = await MeasureAsync(corpus, MemoryRankingStrategyKind.ScoreMerge);
            var degraded = await MeasureAsync(corpus, MemoryRankingStrategyKind.GraphBoosted, withGraph: false);

            Assert.Equal(baseline.Mrr, degraded.Mrr, 9);
            Assert.Equal(baseline.RecallAtK, degraded.RecallAtK, 9);
        }
    }

    private async Task<Row> MeasureAsync(Corpus corpus, MemoryRankingStrategyKind strategy, bool withGraph = true)
    {
        var store = new InMemoryVectorStore();
        var vector = new VectorMemoryBackend(
            store,
            new DefaultRagService(store, new BagOfWordsEmbeddingGenerator()),
            BagOfWordsEmbeddingGenerator.Dimensions);
        var rankingStore = new InMemoryMemoryRankingPolicyStore();
        await rankingStore.UpsertAsync(
            MemoryRankingPolicy.CreateDefault(Tenant) with
            {
                Strategy = strategy,
                TopKPerBackend = 20,
                FinalTopK = 5,
                ImportanceWeight = strategy == MemoryRankingStrategyKind.RecencyImportance ? 0.3 : 0
            },
            TestContext.Current.CancellationToken);

        var idByKey = new Dictionary<string, string>();
        var service = new CompositeMemoryService(
            [new InMemoryFullTextMemoryBackend(), vector],
            rankingPolicyStore: rankingStore,
            rankers:
            [
                new ScoreMergeRanker(),
                new RecencyImportanceRanker(),
                new ReciprocalRankFusionMemoryRanker(),
                new WeightedFusionMemoryRanker(),
                new GraphBoostedMemoryRanker()
            ],
            graphRecall: withGraph && strategy == MemoryRankingStrategyKind.GraphBoosted
                ? new LinkingGraphRecall(corpus, idByKey)
                : null);

        foreach (var fact in corpus.Facts)
        {
            var saved = await service.SaveAsync(
                Tenant,
                User,
                new SaveMemoryCommand(fact.Content, "session-1", Guid.NewGuid().ToString(), "fact", fact.Importance, "quality corpus"),
                cancellationToken: TestContext.Current.CancellationToken);
            idByKey[fact.Key] = saved.Id;
        }

        double precision = 0, recall = 0, mrr = 0;
        foreach (var question in corpus.Questions)
        {
            var results = await service.SearchAsync(
                Tenant, User, question.Text, limit: 5, cancellationToken: TestContext.Current.CancellationToken);
            var relevant = question.Relevant.Select(key => idByKey[key]).ToHashSet(StringComparer.Ordinal);
            var topK = results.Take(K).Select(result => result.Id).ToArray();
            var hits = topK.Count(relevant.Contains);
            precision += (double)hits / K;
            recall += (double)hits / relevant.Count;
            var rank = results.Select((result, index) => (result, index)).FirstOrDefault(pair => relevant.Contains(pair.result.Id));
            mrr += rank.result is null ? 0 : 1.0 / (rank.index + 1);
        }

        var count = corpus.Questions.Length;
        return new Row(corpus.Language, strategy.ToString(), precision / count, recall / count, mrr / count);
    }

    private void Print(IReadOnlyList<Row> rows)
    {
        var table = new StringBuilder()
            .AppendLine(CultureInfo.InvariantCulture, $"{"language",-8} {"strategy",-22} {"P@" + K,6} {"R@" + K,6} {"MRR",6}");
        foreach (var row in rows)
        {
            table.AppendLine(CultureInfo.InvariantCulture,
                $"{row.Language,-8} {row.Strategy,-22} {row.PrecisionAtK,6:0.00} {row.RecallAtK,6:0.00} {row.Mrr,6:0.00}");
        }

        output.WriteLine(table.ToString());
    }

    /// <summary>A graph recall fake that links a few queries to the memory of the entity they name.</summary>
    private sealed class LinkingGraphRecall(Corpus corpus, Dictionary<string, string> idByKey) : IMemoryGraphRecall
    {
        public bool Enabled => true;
        public double Boost => 0.2;
        public int MaxAdded => 0;

        public Task<IReadOnlyList<MemoryGraphRecallHit>> FindAsync(
            string tenantId, string userId, string query, int limit, CancellationToken cancellationToken)
        {
            var question = corpus.Questions.FirstOrDefault(candidate => candidate.Text == query);
            IReadOnlyList<MemoryGraphRecallHit> hits = question?.GraphLinks is { } links
                ? links.Select(key => new MemoryGraphRecallHit(idByKey[key], 1.0, [key], ViaRelation: false)).ToArray()
                : [];
            return Task.FromResult(hits);
        }
    }
}

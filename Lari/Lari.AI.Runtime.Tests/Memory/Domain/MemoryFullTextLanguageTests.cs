using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Persistence.PostgreSql.Memory;
using Lari.AI.Runtime.Memory.Application;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Domain;

/// <summary>The language of the full-text memory tier: the setting, its validation, the in-process analysis and the PostgreSQL text search SQL.</summary>
public sealed class MemoryFullTextLanguageTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static async Task<IReadOnlyList<string>> SearchAsync(MemoryFullTextLanguage language, string[] contents, string query)
    {
        var backend = new InMemoryFullTextMemoryBackend(MemoryFullTextOptions.For(language));
        for (var index = 0; index < contents.Length; index++)
        {
            await backend.SaveAsync(
                new UserMemory($"m{index}", contents[index], "t", "u", "s", "r", "fact", 3, "why", T0), TestContext.Current.CancellationToken);
        }

        return (await backend.SearchAsync("t", "u", query, null, 10, TestContext.Current.CancellationToken)).Select(r => r.Id).ToArray();
    }

    // The setting

    [Theory]
    [InlineData(null, MemoryFullTextLanguage.Simple)]
    [InlineData("", MemoryFullTextLanguage.Simple)]
    [InlineData("simple", MemoryFullTextLanguage.Simple)]
    [InlineData("English", MemoryFullTextLanguage.English)]
    [InlineData(" PORTUGUESE ", MemoryFullTextLanguage.Portuguese)]
    public void Parse_AcceptsTheThreeLanguagesInAnyCase(string? value, MemoryFullTextLanguage expected)
        => Assert.Equal(expected, MemoryFullTextOptions.Parse(value));

    [Fact]
    public void Validate_NamesTheKeyAndTheAcceptedValues_ForAnUnknownLanguage()
    {
        var exception = Assert.Throws<InvalidOperationException>(() => new MemoryFullTextOptions { Language = "klingon" }.Validate());

        Assert.Contains("Memory:FullText:Language", exception.Message, StringComparison.Ordinal);
        Assert.Contains("'klingon'", exception.Message, StringComparison.Ordinal);
        Assert.Contains("simple, english, portuguese", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheDefault_IsSimple()
    {
        var services = new ServiceCollection();
        services.AddLariMemoryFullText(new ConfigurationBuilder().Build());

        var options = services.BuildServiceProvider().GetRequiredService<MemoryFullTextOptions>();

        Assert.Equal(MemoryFullTextLanguage.Simple, options.ParsedLanguage);
    }

    [Fact]
    public void AddLariMemoryFullText_BindsTheLanguageFromConfiguration()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Memory:FullText:Language"] = "portuguese" })
            .Build();
        services.AddLariMemoryFullText(configuration);
        services.AddSingleton<IMemoryBackend, InMemoryFullTextMemoryBackend>();

        using var provider = services.BuildServiceProvider();

        Assert.Equal(MemoryFullTextLanguage.Portuguese, provider.GetRequiredService<MemoryFullTextOptions>().ParsedLanguage);
        Assert.IsType<InMemoryFullTextMemoryBackend>(provider.GetRequiredService<IMemoryBackend>());
    }

    [Fact]
    public void AddLariMemoryFullText_WithAnUnknownLanguage_StopsTheHostAtStartWithAPreciseMessage()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Memory:FullText:Language"] = "french" })
            .Build();

        var exception = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddLariMemoryFullText(configuration));

        Assert.Contains("Memory:FullText:Language is 'french'", exception.Message, StringComparison.Ordinal);
    }

    // The in-process analysis

    [Theory]
    [InlineData("Ação", "acao")]
    [InlineData("coração", "coracao")]
    [InlineData("ÇÃO", "cao")]
    [InlineData("naïve café", "naive cafe")]
    public void FoldAccents_LowercasesAndRemovesTheAccents(string text, string expected)
        => Assert.Equal(expected, MemoryTextAnalyzer.FoldAccents(text));

    [Theory]
    [InlineData("cachorros", "cachorro")]
    [InlineData("ações", "ação")]
    [InlineData("animais", "animal")]
    [InlineData("flores", "flor")]
    [InlineData("homens", "homem")]
    public void Portuguese_FoldsPlurals(string plural, string singular)
        => Assert.Equal(
            new MemoryTextAnalyzer(MemoryFullTextLanguage.Portuguese).Terms(singular),
            new MemoryTextAnalyzer(MemoryFullTextLanguage.Portuguese).Terms(plural));

    [Theory]
    [InlineData("dogs", "dog")]
    [InlineData("cities", "city")]
    [InlineData("boxes", "box")]
    [InlineData("classes", "class")]
    public void English_FoldsPlurals(string plural, string singular)
        => Assert.Equal(
            new MemoryTextAnalyzer(MemoryFullTextLanguage.English).Terms(singular),
            new MemoryTextAnalyzer(MemoryFullTextLanguage.English).Terms(plural));

    [Fact]
    public void Simple_KeepsTheWordsAsWritten()
    {
        var terms = new MemoryTextAnalyzer(MemoryFullTextLanguage.Simple).Terms("O cachorro de Zéfiro e as ações");

        Assert.Contains("cachorro", terms);
        Assert.Contains("de", terms);
        Assert.Contains("ações", terms);
        Assert.DoesNotContain("acao", terms);
    }

    // The in-memory backend, with pt-BR and en corpora

    private static readonly string[] PortugueseCorpus =
    [
        "O usuário prefere café sem açúcar pela manhã",
        "A reunião semanal da equipe é na segunda-feira",
        "Os cachorros do usuário gostam de passear no parque",
        "O aniversário da esposa é no dia doze de maio",
        "A ação de marketing começa em março"
    ];

    private static readonly string[] EnglishCorpus =
    [
        "The user prefers black coffee without sugar in the morning",
        "The weekly team meeting is on Monday",
        "The dogs of the user like to walk in the park",
        "The birthday of the wife is on the twelfth of May",
        "The marketing campaign starts in March"
    ];

    [Fact]
    public async Task Portuguese_AnUnaccentedQueryFindsTheAccentedMemory_ButSimpleDoesNot()
    {
        Assert.Equal(["m0"], await SearchAsync(MemoryFullTextLanguage.Portuguese, PortugueseCorpus, "cafe acucar manha"));
        Assert.Equal(["m4"], await SearchAsync(MemoryFullTextLanguage.Portuguese, PortugueseCorpus, "acao marketing"));
        Assert.Empty(await SearchAsync(MemoryFullTextLanguage.Simple, PortugueseCorpus, "cafe acucar manha"));
    }

    [Fact]
    public async Task Portuguese_AnAccentedQueryFindsAnUnaccentedMemory()
    {
        var corpus = new[] { "Reuniao com a diretoria na sexta", "Almoco no restaurante novo" };

        Assert.Equal(["m0"], await SearchAsync(MemoryFullTextLanguage.Portuguese, corpus, "reunião diretoria"));
        Assert.Equal(["m1"], await SearchAsync(MemoryFullTextLanguage.Portuguese, corpus, "almoço"));
    }

    [Fact]
    public async Task Portuguese_PluralAndSingularFindEachOther()
    {
        Assert.Equal(["m2"], await SearchAsync(MemoryFullTextLanguage.Portuguese, PortugueseCorpus, "cachorro parque"));
        Assert.Equal(["m2"], await SearchAsync(MemoryFullTextLanguage.Portuguese, PortugueseCorpus, "cachorros"));
        Assert.Empty(await SearchAsync(MemoryFullTextLanguage.Simple, PortugueseCorpus, "cachorro"));
    }

    [Fact]
    public async Task Portuguese_StopWordsDoNotMatch()
    {
        // Every memory holds "de", "da", "o", "no": a query of only those words finds nothing, and a content word wins over them.
        Assert.Empty(await SearchAsync(MemoryFullTextLanguage.Portuguese, PortugueseCorpus, "o de da no"));
        Assert.Equal(["m3"], await SearchAsync(MemoryFullTextLanguage.Portuguese, PortugueseCorpus, "o aniversário de maio no dia"));
    }

    [Fact]
    public async Task English_PluralAndSingularFindEachOther_AndStopWordsDoNotMatch()
    {
        Assert.Equal(["m2"], await SearchAsync(MemoryFullTextLanguage.English, EnglishCorpus, "dog park"));
        Assert.Equal(["m2"], await SearchAsync(MemoryFullTextLanguage.English, EnglishCorpus, "dogs"));
        Assert.Empty(await SearchAsync(MemoryFullTextLanguage.English, EnglishCorpus, "the of in is"));
        Assert.Equal(["m3"], await SearchAsync(MemoryFullTextLanguage.English, EnglishCorpus, "the birthday of the wife"));
    }

    [Fact]
    public async Task English_AccentedWordsMatchWithoutTheAccent()
    {
        var corpus = new[] { "The cafe near the office serves a good resume of the news" };

        Assert.Equal(["m0"], await SearchAsync(MemoryFullTextLanguage.English, corpus, "café résumé"));
    }

    [Fact]
    public async Task EveryLanguageStillMatchesExactWords_AndScoresStayBetweenZeroAndOne()
    {
        foreach (var language in Enum.GetValues<MemoryFullTextLanguage>())
        {
            var backend = new InMemoryFullTextMemoryBackend(MemoryFullTextOptions.For(language));
            await backend.SaveAsync(new UserMemory("m", "zephyr quartz marmot", "t", "u", "s", "r", "fact", 3, "why", T0), TestContext.Current.CancellationToken);

            var results = await backend.SearchAsync("t", "u", "zephyr quartz", null, 5, TestContext.Current.CancellationToken);

            var hit = Assert.Single(results);
            Assert.InRange(hit.Score, 0.0, 1.0);
        }
    }

    // PostgreSQL text search SQL (cannot be run here: checked as text)

    [Fact]
    public void Postgres_Simple_UsesTheBuiltInConfigurationAndNeedsNoSetup()
    {
        Assert.Equal("simple", PostgresMemoryTextSearch.Configuration(MemoryFullTextLanguage.Simple));
        Assert.Equal(string.Empty, PostgresMemoryTextSearch.CreateConfigurationSql(MemoryFullTextLanguage.Simple));
        Assert.False(PostgresMemoryTextSearch.NeedsUnaccent(MemoryFullTextLanguage.Simple));
        var search = PostgresMemoryTextSearch.SearchSql(MemoryFullTextLanguage.Simple);
        Assert.Contains("to_tsvector('simple'::regconfig, content) @@ to_tsquery('simple'::regconfig, @query)", search, StringComparison.Ordinal);
        Assert.Contains("ts_rank(to_tsvector('simple'::regconfig, content), to_tsquery('simple'::regconfig, @query), 32)", search, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(MemoryFullTextLanguage.Portuguese, "lari_pt", "portuguese")]
    [InlineData(MemoryFullTextLanguage.English, "lari_en", "english")]
    public void Postgres_Language_UsesACustomConfigurationWithUnaccentInTheIndexAndTheQuery(MemoryFullTextLanguage language, string name, string builtIn)
    {
        Assert.True(PostgresMemoryTextSearch.NeedsUnaccent(language));
        Assert.Equal(name, PostgresMemoryTextSearch.Configuration(language));

        var configuration = PostgresMemoryTextSearch.CreateConfigurationSql(language);
        Assert.Contains($"CREATE TEXT SEARCH CONFIGURATION {name} (COPY = {builtIn})", configuration, StringComparison.Ordinal);
        Assert.Contains($"ALTER MAPPING FOR hword, hword_part, word WITH unaccent, {builtIn}_stem", configuration, StringComparison.Ordinal);
        Assert.Contains("IF NOT EXISTS (SELECT 1 FROM pg_ts_config", configuration, StringComparison.Ordinal);

        var index = PostgresMemoryTextSearch.EnsureIndexSql(language);
        Assert.Contains($"CREATE INDEX ix_lari_memories_fts ON lari_memories USING GIN (to_tsvector('{name}'::regconfig, content))", index, StringComparison.Ordinal);
        // The index of another configuration is dropped and rebuilt: the check compares the stored definition with the configuration.
        Assert.Contains($"position('{name}' IN existing) = 0", index, StringComparison.Ordinal);
        Assert.Contains("DROP INDEX ix_lari_memories_fts", index, StringComparison.Ordinal);

        // The query uses the very expression of the index, so the index can serve it.
        var search = PostgresMemoryTextSearch.SearchSql(language);
        Assert.Contains($"to_tsvector('{name}'::regconfig, content) @@ to_tsquery('{name}'::regconfig, @query)", search, StringComparison.Ordinal);
    }

    [Fact]
    public void Postgres_ExtensionRefusedMessage_NamesTheSettingTheExtensionAndTheWayOut()
    {
        var message = PostgresMemoryTextSearch.ExtensionRefusedMessage(MemoryFullTextLanguage.Portuguese, "permission denied to create extension");

        Assert.Contains("Memory:FullText:Language is 'portuguese'", message, StringComparison.Ordinal);
        Assert.Contains("CREATE EXTENSION unaccent", message, StringComparison.Ordinal);
        Assert.Contains("permission denied to create extension", message, StringComparison.Ordinal);
        Assert.Contains("'simple'", message, StringComparison.Ordinal);
    }

    [Fact]
    public void Postgres_TheIndexSql_NeverLeavesAStaleIndexForSimple()
    {
        var index = PostgresMemoryTextSearch.EnsureIndexSql(MemoryFullTextLanguage.Simple);

        Assert.Contains("position('simple' IN existing) = 0", index, StringComparison.Ordinal);
        Assert.Contains("to_tsvector('simple'::regconfig, content)", index, StringComparison.Ordinal);
    }
}

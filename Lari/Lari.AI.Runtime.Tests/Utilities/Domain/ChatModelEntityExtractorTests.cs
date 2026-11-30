using Lari.AI.Runtime.Retrieval.EntityExtraction;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Utilities.Domain;

/// <summary>
/// Chat-model entity extraction: the prompt, the lenient parsing, the deterministic filter and cap, skipping and batching of
/// chunks, the per-chunk fallback and the per-document mention rule.
/// </summary>
public sealed class ChatModelEntityExtractorTests
{
    private const string Prose =
        "Microsoft and Anthropic describe how the platform stores documents in MongoDB and links them through Neo4j in every deployment.";

    [Fact]
    public async Task ExtractAsync_ReturnsEntitiesFromChatClientResponse()
    {
        var client = new StubChatClient(_ => """{"1":[["Microsoft","organization"],["Seattle","location"]]}""");
        var extractor = new ChatModelEntityExtractor(client);

        var entities = await extractor.ExtractAsync(
            "Microsoft is based in Seattle.", TestContext.Current.CancellationToken);

        Assert.Equal(2, entities.Count);
        Assert.Equal("Microsoft", entities[0].Name);
        Assert.Equal("organization", entities[0].Type);
        Assert.Equal("microsoft", entities[0].NormalizedName);
        Assert.Equal("entity-microsoft", entities[0].Id);
        Assert.Equal("Seattle", entities[1].Name);
        Assert.Equal("location", entities[1].Type);
        Assert.Equal(1, client.CallCount);
    }

    [Fact]
    public async Task ExtractAsync_UsesTheCompactPromptWithNoSamplingParametersNoReasoningAndASmallOutputCap()
    {
        var client = new StubChatClient(_ => """{"1":[]}""");
        var extractor = new ChatModelEntityExtractor(client);

        await extractor.ExtractAsync("Who founded Anthropic?", TestContext.Current.CancellationToken);

        var prompt = Assert.Single(client.Prompts);
        Assert.Contains("file names or paths", prompt);
        Assert.Contains("code identifiers", prompt);
        Assert.Contains("configuration keys", prompt);
        Assert.Contains("version numbers", prompt);
        Assert.Contains("HTTP, JSON", prompt);
        Assert.Contains("Who founded Anthropic?", prompt);
        var options = Assert.Single(client.Options);
        // Newer Anthropic API versions refuse temperature, top_p and top_k, and thinking would eat the small output cap.
        Assert.Null(options!.Temperature);
        Assert.Null(options.TopP);
        Assert.Null(options.TopK);
        Assert.Equal(ReasoningEffort.None, options.Reasoning?.Effort);
        Assert.InRange(options.MaxOutputTokens ?? int.MaxValue, 1, 400);
    }

    [Fact]
    public async Task ExtractAsync_EmptyContent_DoesNotCallChatClient()
    {
        var client = new StubChatClient(_ => "unused");
        var extractor = new ChatModelEntityExtractor(client);

        var entities = await extractor.ExtractAsync("   ", TestContext.Current.CancellationToken);

        Assert.Empty(entities);
        Assert.Equal(0, client.CallCount);
    }

    [Fact]
    public async Task ExtractAsync_AQueryIsNotSkippedForBeingShort()
    {
        var client = new StubChatClient(_ => """{"1":[["Qdrant","product"]]}""");
        var extractor = new ChatModelEntityExtractor(client);

        var entities = await extractor.ExtractAsync("Qdrant?", TestContext.Current.CancellationToken);

        Assert.Equal("Qdrant", Assert.Single(entities).Name);
    }

    [Fact]
    public void ParseBatch_ToleratesFencedCodeBlockAndProse()
    {
        const string response = """
            Here is what I found:

            ```json
            {"1":[["OpenAI","organization"]]}
            ```

            Hope that helps.
            """;

        var parsed = ChatModelEntityExtractor.ParseBatch(response, 1, 8);

        var entity = Assert.Single(parsed[0]!);
        Assert.Equal("OpenAI", entity.Name);
        Assert.Equal("organization", entity.Type);
    }

    [Fact]
    public void ParseBatch_AcceptsTheLegacyObjectArrayForASingleChunk()
    {
        var parsed = ChatModelEntityExtractor.ParseBatch(
            """[{"name": "Microsoft", "type": "organization"}, {"name": "Seattle", "type": "location"}]""", 1, 8);

        Assert.Equal(["Microsoft", "Seattle"], parsed[0]!.Select(e => e.Name));
    }

    [Fact]
    public void ParseBatch_ReadsEveryChunkAndMarksMissingOnesUnreadable()
    {
        var parsed = ChatModelEntityExtractor.ParseBatch(
            """{"1":[["Anthropic","organization"]],"3":[]}""", 3, 8);

        Assert.Equal("Anthropic", Assert.Single(parsed[0]!).Name);
        Assert.Null(parsed[1]);
        Assert.NotNull(parsed[2]);
        Assert.Empty(parsed[2]!);
    }

    [Fact]
    public void ParseBatch_GarbageIsUnreadable()
    {
        Assert.All(ChatModelEntityExtractor.ParseBatch("I cannot help with that.", 2, 8), Assert.Null);
        Assert.All(ChatModelEntityExtractor.ParseBatch("{\"1\": [[\"Anthro", 2, 8), Assert.Null);
        Assert.All(ChatModelEntityExtractor.ParseBatch(null, 2, 8), Assert.Null);
    }

    [Fact]
    public void ParseBatch_FiltersJunkDeduplicatesAndNormalizesTypes()
    {
        const string response = """
            {"1":[["index.md","other"],["Lari.AI.Runtime","product"],["HTTP","technology"],["MongoDB","Database"],
            ["  mongodb ","technology"],["TenantId","technology"],["Anthropic","company"],["---","other"],["Seattle"]]}
            """;

        var entities = ChatModelEntityExtractor.ParseBatch(response, 1, 8)[0]!;

        Assert.Equal(["MongoDB", "Anthropic", "Seattle"], entities.Select(e => e.Name));
        Assert.Equal(["technology", "organization", "other"], entities.Select(e => e.Type));
    }

    [Fact]
    public void ParseBatch_CapsAtMaxEntitiesPerChunk()
    {
        var items = Enumerable.Range(0, 30).Select(i => $"[\"Entity Number {(char)('A' + i % 26)}{i}\",\"concept\"]");
        var response = $"{{\"1\":[{string.Join(",", items)}]}}";

        Assert.Equal(8, ChatModelEntityExtractor.ParseBatch(response, 1, 8)[0]!.Count);
        Assert.Equal(3, ChatModelEntityExtractor.ParseBatch(response, 1, 3)[0]!.Count);
    }

    [Fact]
    public void ParseEntities_RecoversNamesFromAnAnswerThatIsNotJson()
    {
        var entities = ChatModelEntityExtractor.ParseEntities(
            """Sure: "name": "Qdrant", "type": "product" and "name": "Redis", "type": "technology" """);

        Assert.Equal(["Qdrant", "Redis"], entities.Select(e => e.Name));
    }

    [Theory]
    [InlineData("  Microsoft  ", "microsoft")]
    [InlineData("OpenAI, Inc.", "openai, inc")]
    [InlineData("  (Contoso)  ", "contoso")]
    [InlineData("Multi   line\tterm", "multi line term")]
    [InlineData("`Fancy quoted`", "fancy quoted")]
    public void NormalizeName_TrimsLowercasesAndCollapsesWhitespace(string name, string expected)
    {
        Assert.Equal(expected, ChatModelEntityExtractor.NormalizeName(name));
    }

    [Theory]
    [InlineData("Short.", false)]
    [InlineData("", false)]
    [InlineData("```csharp\nvar x = new Foo();\nvar y = new Bar();\nvar z = new Baz();\nConsole.WriteLine(x);\n```", false)]
    [InlineData("| Name | Value |\n|---|---|\n| Alpha | One two three four five six seven eight nine ten |\n| Beta | Eleven twelve thirteen fourteen |", false)]
    [InlineData("- `IMemoryService`\n- `IRagManagementService`\n- `IEntityExtractor`\n- `IGraphDocumentStore`\n- `IChatClientProvider`", false)]
    [InlineData("See https://example.com/a/very/long/path/that/is/not/prose/at/all/but/is/long/enough/to/pass/the/limit", false)]
    [InlineData(Prose, true)]
    public void CanCarryEntities_SkipsChunksWithoutProse(string content, bool expected)
    {
        Assert.Equal(expected, ChatModelEntityExtractor.CanCarryEntities(content, 80));
    }

    [Fact]
    public void BuildBatches_GroupsByCountAndCharacterBudgetAndKeepsAHugeChunkAlone()
    {
        var items = new List<(int, string)> { (0, "aaa"), (1, "bbb"), (2, "ccc"), (3, "ddd"), (4, "eee") };

        var byCount = ChatModelEntityExtractor.BuildBatches(items, 2, 1000);
        Assert.Equal([2, 2, 1], byCount.Select(batch => batch.Count));

        var byChars = ChatModelEntityExtractor.BuildBatches(items, 10, 7);
        Assert.Equal([2, 2, 1], byChars.Select(batch => batch.Count));

        var huge = ChatModelEntityExtractor.BuildBatches([(0, "aaa"), (1, new string('x', 50)), (2, "ccc")], 10, 10);
        Assert.Equal([1, 1, 1], huge.Select(batch => batch.Count));
    }

    [Fact]
    public async Task ExtractDocumentAsync_BatchesChunksSkipsThinOnesAndAnswersPerChunk()
    {
        var client = new StubChatClient(prompt =>
            prompt.Contains("[3]", StringComparison.Ordinal) && prompt.Contains("[4]", StringComparison.Ordinal)
                ? """{"1":[["Anthropic","organization"]],"2":[["Redis","technology"]],"3":[["Redis","technology"]],"4":[]}"""
                : """{"1":[["Neo4j","product"]]}""");
        var extractor = new ChatModelEntityExtractor(client, options: new EntityExtractionOptions { BatchSize = 4 });
        string[] chunks = [Prose, "Too short.", Prose + " One.", Prose + " Two.", Prose + " Three.", Prose + " Four."];

        var result = await extractor.ExtractDocumentAsync(chunks, "tenant-1", 2, TestContext.Current.CancellationToken);

        Assert.Equal(6, result.Count);
        Assert.Empty(result[1]); // thin chunk, never sent
        Assert.Equal(2, client.CallCount); // five eligible chunks in batches of 4 and 1, not six calls
        Assert.DoesNotContain(client.Prompts, prompt => prompt.Contains("Too short.", StringComparison.Ordinal));
        Assert.Equal("Anthropic", Assert.Single(result[0]).Name);
        Assert.Equal("Redis", Assert.Single(result[2]).Name); // technology kept: mentioned in two chunks
        Assert.Equal("Redis", Assert.Single(result[3]).Name);
    }

    [Fact]
    public async Task ExtractDocumentAsync_SmallDocumentKeepsSingleMentionTechnologyButJunkIsStillFiltered()
    {
        var client = new StubChatClient(_ => """{"1":[["Redis","technology"],["appsettings.json","technology"]]}""");
        var extractor = new ChatModelEntityExtractor(client);

        var result = await extractor.ExtractDocumentAsync([Prose], "t", 1, TestContext.Current.CancellationToken);

        Assert.Equal("Redis", Assert.Single(result[0]).Name);
    }

    [Fact]
    public async Task ExtractDocumentAsync_LargerDocumentStillDropsSingleMentionTechnology()
    {
        var client = new StubChatClient(_ => """{"1":[["Redis","technology"]],"2":[],"3":[]}""");
        var extractor = new ChatModelEntityExtractor(client);

        var result = await extractor.ExtractDocumentAsync([Prose, Prose + " Two.", Prose + " Three."], "t", 1, TestContext.Current.CancellationToken);

        Assert.All(result, entities => Assert.Empty(entities));
    }

    [Fact]
    public async Task ExtractDocumentAsync_UnreadableBatchAnswerFallsBackToOneCallPerChunk()
    {
        var client = new StubChatClient(prompt =>
            prompt.Contains("[2]", StringComparison.Ordinal)
                ? "I am sorry, I cannot do that."
                : """{"1":[["Qdrant","product"]]}""");
        var extractor = new ChatModelEntityExtractor(client, options: new EntityExtractionOptions { BatchSize = 4 });

        var result = await extractor.ExtractDocumentAsync([Prose, Prose + " Two."], "t", 1, TestContext.Current.CancellationToken);

        Assert.Equal(3, client.CallCount); // one batch call, then one per unreadable chunk
        Assert.Equal("Qdrant", Assert.Single(result[0]).Name);
        Assert.Equal("Qdrant", Assert.Single(result[1]).Name);
    }

    [Fact]
    public async Task ExtractDocumentAsync_UnreadableBatchAnswer_LogsTheFallbackCountsWithoutContent()
    {
        var client = new StubChatClient(_ => "I am sorry, I cannot do that.");
        var logger = new CapturingLogger();
        var extractor = new ChatModelEntityExtractor(client, options: new EntityExtractionOptions { BatchSize = 4 }, logger: logger);

        await extractor.ExtractDocumentAsync([Prose, Prose + " Two."], "t", 1, TestContext.Current.CancellationToken);

        var line = Assert.Single(logger.Lines);
        Assert.Contains("2 of 2 chunks in 1 batches", line, StringComparison.Ordinal);
        Assert.DoesNotContain("Microsoft", line, StringComparison.Ordinal);
    }

    private sealed class CapturingLogger : Microsoft.Extensions.Logging.ILogger
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel,
            Microsoft.Extensions.Logging.EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (Lines)
            {
                Lines.Add(formatter(state, exception));
            }
        }
    }

    [Fact]
    public async Task ExtractDocumentAsync_BatchSizeOneIsOneCallPerChunk()
    {
        var client = new StubChatClient(_ => """{"1":[["Qdrant","product"]]}""");
        var extractor = new ChatModelEntityExtractor(client, options: new EntityExtractionOptions { BatchSize = 1 });

        await extractor.ExtractDocumentAsync([Prose, Prose + " A.", Prose + " B."], null, 1, TestContext.Current.CancellationToken);

        Assert.Equal(3, client.CallCount);
    }

    [Fact]
    public async Task ExtractDocumentAsync_NoEligibleChunkMeansNoModelCall()
    {
        var client = new StubChatClient(_ => "unused");
        var extractor = new ChatModelEntityExtractor(client);

        var result = await extractor.ExtractDocumentAsync(["tiny", "```\ncode only\n```"], null, 2, TestContext.Current.CancellationToken);

        Assert.All(result, Assert.Empty);
        Assert.Equal(0, client.CallCount);
    }

    [Fact]
    public void ApplyMinMentions_KeepsNamedTypesAndRepeatedEntitiesOnly()
    {
        var once = Entity("Neo4j", "product");
        var oneTech = Entity("OpenTelemetry", "technology");
        var twiceA = Entity("Helm", "technology");
        var twiceB = Entity("Helm", "technology");
        var concept = Entity("graph retrieval", "concept");

        var kept = ChatModelEntityExtractor.ApplyMinMentions([[once, oneTech, twiceA, concept], [twiceB], [concept]], 2);

        Assert.Equal(["Neo4j", "Helm", "graph retrieval"], kept[0].Select(e => e.Name));
        Assert.Equal(["Helm"], kept[1].Select(e => e.Name));
        Assert.Equal(["graph retrieval"], kept[2].Select(e => e.Name));
    }

    [Theory]
    [InlineData(0, 2, 1)]
    [InlineData(1, 2, 1)]
    [InlineData(2, 5, 1)]
    [InlineData(3, 2, 2)]
    [InlineData(10, 3, 3)]
    [InlineData(10, 1, 1)]
    public void EffectiveMinMentions_SmallDocumentsKeepSingleMentions(int chunkCount, int configured, int expected)
    {
        Assert.Equal(expected, ChatModelEntityExtractor.EffectiveMinMentions(chunkCount, configured));
    }

    [Fact]
    public void ApplyMinMentions_MinOneKeepsEverythingAndTheMostFrequentTypeWins()
    {
        var kept = ChatModelEntityExtractor.ApplyMinMentions(
            [[Entity("Loki", "technology")], [Entity("Loki", "product")], [Entity("Loki", "technology")], [Entity("Kafka", "other")]], 1);

        Assert.Equal("technology", kept[1].Single().Type);
        Assert.Equal("Kafka", kept[3].Single().Name);
        // a tie goes to the named type
        var tie = ChatModelEntityExtractor.ApplyMinMentions([[Entity("Loki", "technology")], [Entity("Loki", "product")]], 2);
        Assert.All(tie.SelectMany(list => list), e => Assert.Equal("product", e.Type));
        Assert.Equal(2, tie.Sum(list => list.Count));
    }

    private static Lari.AI.Core.Retrieval.Domain.GraphEntity Entity(string name, string type)
        => new($"entity-{name.ToLowerInvariant().Replace(' ', '-')}", name, type, name.ToLowerInvariant());

    private sealed class StubChatClient(Func<string, string> answer) : IChatClient
    {
        private int _calls;

        public int CallCount => Volatile.Read(ref _calls);
        public System.Collections.Concurrent.ConcurrentBag<string> PromptBag { get; } = [];
        public System.Collections.Concurrent.ConcurrentBag<ChatOptions?> OptionBag { get; } = [];
        public IReadOnlyList<string> Prompts => PromptBag.ToArray();
        public IReadOnlyList<ChatOptions?> Options => OptionBag.ToArray();

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            var prompt = string.Join("\n", messages.Select(message => message.Text));
            PromptBag.Add(prompt);
            OptionBag.Add(options);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, answer(prompt))));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}

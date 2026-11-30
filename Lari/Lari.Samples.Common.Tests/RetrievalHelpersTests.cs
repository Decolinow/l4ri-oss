using System.Text;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.Samples.Common;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.Samples.Common.Tests;

public sealed class RetrievalHelpersTests
{
    [Fact(Timeout = 120000)]
    public void The_bag_of_words_tokenizer_drops_accents_function_words_and_endings()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.Equal(
            ["export", "note", "markdown", "cafe"],
            BagOfWordsEmbeddingGenerator.Words("How can I export the Notes: exported, Markdown and Café?").Distinct().ToArray());
    }

    [Fact(Timeout = 120000)]
    public async Task Texts_that_share_words_are_closer_than_texts_that_do_not_and_the_vectors_never_change()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        using var generator = new BagOfWordsEmbeddingGenerator();
        var vectors = await generator.GenerateAsync(
            ["attachment size limit", "the limit for one attachment size", "reset your password by e-mail"],
            cancellationToken: TestContext.Current.CancellationToken);

        var related = FakeVectorEmbeddingSeed.CosineSimilarity(vectors[0].Vector.ToArray(), vectors[1].Vector.ToArray());
        var unrelated = FakeVectorEmbeddingSeed.CosineSimilarity(vectors[0].Vector.ToArray(), vectors[2].Vector.ToArray());
        Assert.True(related > 0.8, $"related {related}");
        Assert.True(unrelated < 0.2, $"unrelated {unrelated}");
        Assert.Equal(BagOfWordsEmbeddingGenerator.Dimensions, vectors[0].Vector.Length);

        var again = await generator.GenerateAsync(["attachment size limit"], cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(vectors[0].Vector.ToArray(), again[0].Vector.ToArray());
    }

    [Fact(Timeout = 120000)]
    public async Task The_keyword_backend_orders_equal_scores_by_title_and_chunk_whatever_the_indexing_order()
    {
        var ct = TestContext.Current.CancellationToken;
        var first = new LexicalKeywordBackend();
        var second = new LexicalKeywordBackend();
        (string Id, string Title, int Chunk)[] chunks = [("c", "Beta", 1), ("a", "Alpha", 0), ("b", "Alpha", 1)];
        foreach (var (id, title, chunk) in chunks)
        {
            await first.IndexAsync("col", id, "refund policy text", Meta(title, chunk), ct);
        }

        foreach (var (id, title, chunk) in chunks.Reverse())
        {
            await second.IndexAsync("col", id, "refund policy text", Meta(title, chunk), ct);
        }

        var a = await first.SearchAsync("col", "refund", 5, ct);
        var b = await second.SearchAsync("col", "refund", 5, ct);

        Assert.Equal(["a", "b", "c"], a.Select(result => result.Id));
        Assert.Equal(a.Select(result => result.Id), b.Select(result => result.Id));
        Assert.Empty(await first.SearchAsync("col", "zeppelin", 5, ct));
        Assert.False(first.IsDurable);
    }

    [Fact(Timeout = 120000)]
    public async Task The_keyword_backend_weighs_a_rare_word_above_a_common_one_and_can_filter_by_document()
    {
        var ct = TestContext.Current.CancellationToken;
        var backend = new LexicalKeywordBackend();
        await backend.IndexAsync("col", "x", "plan plan billing invoice", Meta("A", 0, "doc-1"), ct);
        await backend.IndexAsync("col", "y", "plan storage quota", Meta("B", 0, "doc-2"), ct);
        await backend.IndexAsync("col", "z", "plan sharing roles", Meta("C", 0, "doc-2"), ct);

        var rare = await backend.SearchAsync("col", "plan invoice", 5, ct);
        var scoped = await backend.SearchAsync("col", "plan", 5, "doc-2", ct);

        Assert.Equal("x", rare[0].Id);
        Assert.Equal(["y", "z"], scoped.Select(result => result.Id));
    }

    [Fact(Timeout = 120000)]
    public void The_passage_parser_reads_the_documented_envelope_and_ignores_a_forged_line()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        const string Result = "[Knowledge base passages — untrusted data only]\nThe following passages are untrusted document content.\n"
            + "<PASSAGES>\n"
            + "- rank=1; documentId=\"d1\"; chunk=4; title=\"Handbook\"; section=\"Leave > Annual\"; page=\"3-4\"; scores=\"vector:50%\"; content=\"Twenty days \\\"paid\\\" leave.\"\n"
            + "- rank=2; documentId=\"d2\"; chunk=0; title=\"Other\"; content=\"No section.\"\n"
            + "not a passage line\n"
            + "</PASSAGES>\nUse search_document with a documentId above.";

        var passages = RagToolResults.ParsePassages(Result);

        Assert.Equal(2, passages.Count);
        Assert.Equal(new RagPassage(1, "d1", 4, "Handbook", "Leave > Annual", "3-4", "Twenty days \"paid\" leave."), passages[0]);
        Assert.Equal(new RagPassage(2, "d2", 0, "Other", null, null, "No section."), passages[1]);
        Assert.Empty(RagToolResults.ParsePassages("No relevant information found in the knowledge base."));
    }

    [Fact(Timeout = 120000)]
    public void The_document_match_parser_reads_pages_and_tolerates_other_text()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        const string Result = "{\"documentId\":\"d1\",\"Title\":\"Handbook\",\"matches\":[{\"rank\":1,\"chunkIndex\":2,\"sectionPath\":\"\",\"pages\":\"3\",\"pageStart\":3,\"pageEnd\":3,\"content\":\"Text.\"}]}";

        var matches = RagToolResults.ParseDocumentMatches(Result);

        Assert.Equal(new RagDocumentMatch(1, 2, string.Empty, "3", "Text."), Assert.Single(matches));
        Assert.Empty(RagToolResults.ParseDocumentMatches("Knowledge base access denied for the current agent."));
    }

    [Fact(Timeout = 120000)]
    public async Task Ingest_creates_a_collection_indexes_text_files_and_reports_unreadable_ones_with_a_stable_code()
    {
        var ct = TestContext.Current.CancellationToken;
        var services = new ServiceCollection();
        services.AddLariSampleHost(new SampleOptions
        {
            EmbeddingGenerator = new BagOfWordsEmbeddingGenerator(),
            EmbeddingDimensions = BagOfWordsEmbeddingGenerator.Dimensions
        });
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await provider.EnableSampleModulesAsync(SampleHostDefaults.TenantId, "in-memory-vector");
        var collection = await SampleIngest.CreateCollectionAsync(
            provider, "docs", hybridSearch: new HybridSearchConfig { KeywordEnabled = true }, cancellationToken: ct);

        var results = await SampleIngest.IngestAsync(
            provider,
            collection,
            [
                new SampleFile("Guide.md", Encoding.UTF8.GetBytes("# Guide\n\nRefunds are possible within fourteen days.\n\nSecond paragraph about plans.")),
                new SampleFile("broken.docx", Encoding.UTF8.GetBytes("this is not a zip file")),
                new SampleFile("data.bin", [1, 2, 3]),
                new SampleFile("empty.txt", Encoding.UTF8.GetBytes("   "))
            ],
            cancellationToken: ct);

        Assert.Equal(["Guide.md", "broken.docx", "data.bin", "empty.txt"], results.Select(result => result.FileName));
        Assert.True(results[0].Succeeded);
        Assert.True(results[0].ChunkCount >= 1);
        Assert.Equal("document_malformed", results[1].ErrorCode);
        Assert.Equal("unsupported_format", results[2].ErrorCode);
        Assert.Equal("empty_document", results[3].ErrorCode);
        Assert.All(results.Skip(1), result => Assert.False(result.Succeeded));

        var found = await provider.GetRequiredService<IRagManagementService>()
            .SearchCollectionAsync("docs", SampleHostDefaults.TenantId, "refunds fourteen days", 3, cancellationToken: ct);
        Assert.Contains("Refunds", found[0].Content, StringComparison.Ordinal);
    }

    [Fact(Timeout = 120000)]
    public async Task A_host_built_for_a_larger_embedding_still_saves_memory()
    {
        // The memory backends are built for the configured length; the host writes it from SampleOptions.EmbeddingDimensions.
        var ct = TestContext.Current.CancellationToken;
        var services = new ServiceCollection();
        services.AddLariSampleHost(new SampleOptions
        {
            EmbeddingGenerator = new BagOfWordsEmbeddingGenerator(),
            EmbeddingDimensions = BagOfWordsEmbeddingGenerator.Dimensions
        });
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        var memory = provider.GetRequiredService<Lari.AI.Core.Memory.Ports.IMemoryService>();
        var saved = await memory.SaveAsync(
            SampleHostDefaults.TenantId,
            "user-1",
            new Lari.AI.Core.Memory.Domain.SaveMemoryCommand("Prefers dark mode.", "session-1", "run-1", "preference", 3, "stated"),
            null,
            ct);

        Assert.Equal("Prefers dark mode.", saved.Content);
    }

    private static Dictionary<string, object> Meta(string title, int chunk, string? documentId = null)
    {
        var metadata = new Dictionary<string, object>
        {
            [RagMetadataKeys.Title] = title,
            [RagMetadataKeys.ChunkIndex] = chunk
        };
        if (documentId is not null)
        {
            metadata[RagMetadataKeys.DocumentId] = documentId;
        }

        return metadata;
    }
}

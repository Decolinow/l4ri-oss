using Lari.AI.Core.Documents.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Documents;
using Lari.AI.Documents.Chunking;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Domain;

/// <summary>
/// Page and offset in indexed chunks: a real PDF goes through the parser, the management service and the
/// ingestion runner, and the stored chunk metadata names the page and the character range. The tests do not depend on
/// the platform line break or on how many chunks the budget produces.
/// </summary>
public sealed class RagPageLocationTests
{
    private const string Tenant = "tenant-a";

    private static byte[] BuildPdf()
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        foreach (var lines in new[] { "alphaone|alphatwo|alphathree", "betaone|betatwo|betathree", "gammaone|gammatwo|gammathree" })
        {
            var page = builder.AddPage(PageSize.A4);
            var y = 760.0;
            foreach (var line in lines.Split('|'))
            {
                page.AddText(line, 12, new PdfPoint(50, y), font);
                y -= 24;
            }
        }

        return builder.Build();
    }

    private static async Task<(DefaultRagManagementService Service, TestVectorStore Vectors, InMemoryRagCatalogStore Catalog, RagCollectionRecord Collection)> CreateAsync(int maxTokens)
    {
        var catalog = new InMemoryRagCatalogStore();
        var vectors = new TestVectorStore();
        var service = new DefaultRagManagementService(
            catalog,
            vectors,
            new DefaultRagService(vectors, new CapturingEmbeddingGenerator()),
            new MarkdownAwareChunker(),
            defaultEmbeddingDimensions: 2,
            maxTokensPerChunk: maxTokens,
            chunkerFactory: new DefaultChunkerFactory());
        var collection = await service.CreateCollectionAsync(
            Tenant, new SaveRagCollectionCommand("Docs", null, 2), TestContext.Current.CancellationToken);
        return (service, vectors, catalog, collection);
    }

    private static SaveRagDocumentCommand Command(DocumentContent content)
        => new("Handbook", null, [], 3, "handbook.pdf", "application/pdf", content.Text, PageSpans: content.PageSpans);

    private static async Task<DocumentContent> ExtractAsync()
    {
        using var stream = new MemoryStream(BuildPdf());
        return await new PdfParser().ParseAsync(stream, "handbook.pdf", TestContext.Current.CancellationToken);
    }

    private static int PageOfMarker(string text, bool last)
    {
        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(word => word.StartsWith("alpha", StringComparison.Ordinal) ? 1 : word.StartsWith("beta", StringComparison.Ordinal) ? 2 : 3)
            .ToList();
        return last ? words[^1] : words[0];
    }

    [Theory]
    [InlineData(12)]
    [InlineData(40)]
    [InlineData(500)]
    public async Task APdfIndexedThroughTheManagementService_StoresThePageAndRangeOfEveryChunk(int maxTokens)
    {
        var content = await ExtractAsync();
        var (service, vectors, catalog, collection) = await CreateAsync(maxTokens);

        var document = await service.AddDocumentAsync(collection.Id, Tenant, Command(content), TestContext.Current.CancellationToken);

        Assert.Equal(RagDocumentStatus.Ready, document.Status);
        Assert.NotNull((await catalog.GetDocumentAsync(document.Id, Tenant, TestContext.Current.CancellationToken))!.PageSpans);
        Assert.NotEmpty(vectors.Records);
        foreach (var record in vectors.Records)
        {
            var metadata = record.Metadata!;
            Assert.IsType<int>(metadata[RagMetadataKeys.PageStart]);
            var pageStart = (int)metadata[RagMetadataKeys.PageStart];
            var pageEnd = (int)metadata[RagMetadataKeys.PageEnd];
            var charStart = (int)metadata[RagMetadataKeys.CharStart];
            var charEnd = (int)metadata[RagMetadataKeys.CharEnd];

            // The pages are those of the first and last word of the chunk, and the stored range covers its text.
            var chunkText = (string)metadata[RagMetadataKeys.Content];
            Assert.Equal(PageOfMarker(chunkText, last: false), pageStart);
            Assert.Equal(PageOfMarker(chunkText, last: true), pageEnd);
            Assert.True(pageStart <= pageEnd);
            var range = content.Text[charStart..charEnd];
            foreach (var word in chunkText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                Assert.Contains(word, range);
            }
        }
    }

    [Fact]
    public async Task ABudgetThatFitsTheWholeDocument_ReportsTheFirstAndLastPageOfOneChunk()
    {
        var content = await ExtractAsync();
        var (service, vectors, _, collection) = await CreateAsync(maxTokens: 500);

        await service.AddDocumentAsync(collection.Id, Tenant, Command(content), TestContext.Current.CancellationToken);

        var metadata = Assert.Single(vectors.Records).Metadata!;
        Assert.Equal(1, metadata[RagMetadataKeys.PageStart]);
        Assert.Equal(3, metadata[RagMetadataKeys.PageEnd]);
    }

    [Fact]
    public async Task ADocumentWithoutPageSpans_GetsCharacterRangesAndNoPageKeys()
    {
        var (service, vectors, _, collection) = await CreateAsync(maxTokens: 500);
        const string text = "First paragraph.\n\nSecond paragraph.";

        await service.AddDocumentAsync(
            collection.Id, Tenant,
            new SaveRagDocumentCommand("Notes", null, [], 3, "notes.txt", "text/plain", text),
            TestContext.Current.CancellationToken);

        var metadata = Assert.Single(vectors.Records).Metadata!;
        Assert.False(metadata.ContainsKey(RagMetadataKeys.PageStart));
        Assert.False(metadata.ContainsKey(RagMetadataKeys.PageEnd));
        Assert.Equal(0, metadata[RagMetadataKeys.CharStart]);
        Assert.Equal(text.Length, metadata[RagMetadataKeys.CharEnd]);
    }

    [Fact]
    public async Task UpdatingTheDocument_ReplacesThePageSpansWithTheNewContent()
    {
        var content = await ExtractAsync();
        var (service, _, catalog, collection) = await CreateAsync(maxTokens: 500);
        var document = await service.AddDocumentAsync(collection.Id, Tenant, Command(content), TestContext.Current.CancellationToken);

        var updated = await service.UpdateDocumentAsync(
            document.Id, Tenant,
            new SaveRagDocumentCommand("Handbook", null, [], 3, "handbook.txt", "text/plain", "Plain replacement text."),
            TestContext.Current.CancellationToken);

        Assert.Null(updated!.PageSpans);
        Assert.Null((await catalog.GetDocumentAsync(document.Id, Tenant, TestContext.Current.CancellationToken))!.PageSpans);
    }

    [Fact]
    public void ARecordStoredBeforePageSpansExisted_RoundTripsThroughJsonWithoutThem()
    {
        var now = DateTimeOffset.UtcNow;
        var old = new RagDocumentRecord(
            Guid.CreateVersion7(), Tenant, Guid.CreateVersion7(), "Doc", string.Empty, [], 3, "doc.txt", "text/plain",
            "content", RagDocumentStatus.Ready, [], null, now, now);
        var json = System.Text.Json.JsonSerializer.Serialize(old);
        var withoutMember = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
        withoutMember.Remove(nameof(RagDocumentRecord.PageSpans));

        var restored = System.Text.Json.JsonSerializer.Deserialize<RagDocumentRecord>(withoutMember.ToJsonString())!;
        Assert.Null(restored.PageSpans);

        var spans = new[] { new SourceSpan(1, 0, 10), new SourceSpan(2, 10, 20) };
        var roundTrip = System.Text.Json.JsonSerializer.Deserialize<RagDocumentRecord>(
            System.Text.Json.JsonSerializer.Serialize(old with { PageSpans = spans }))!;
        Assert.Equal(spans, roundTrip.PageSpans);
    }
}

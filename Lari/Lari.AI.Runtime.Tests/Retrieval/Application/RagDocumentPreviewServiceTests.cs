using Lari.AI.Core.Documents.Domain;
using Lari.AI.Core.Documents.Ports;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Documents.Chunking;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using System.Text;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Application;

public sealed class RagDocumentPreviewServiceTests
{
    private static readonly ChunkingOptions DefaultOptions = new()
    {
        Strategy = ChunkingStrategyKind.MarkdownAware,
        MaxTokensPerChunk = 20,
        OverlapTokens = 0,
        SemanticBreakpointPercentile = 0.85
    };

    [Fact]
    public async Task CreatePreviewAsync_ProducesChunksAndSuggestionsWithoutTouchingCatalog()
    {
        var catalog = new InMemoryRagCatalogStore();
        var collection = await CreateCollectionAsync(catalog, "tenant-a");
        var service = CreateService(catalog);

        var preview = await service.CreatePreviewAsync(
            "tenant-a",
            collection.Id,
            "refund-policy.md",
            "text/markdown",
            fileSizeBytes: 128,
            ToStream("# Refund Policy\n\nCustomers can request a refund within thirty days of purchase."),
            DefaultOptions,
            TestContext.Current.CancellationToken);

        Assert.NotEqual(Guid.Empty, preview.PreviewId);
        Assert.Equal("tenant-a", preview.TenantId);
        Assert.NotEmpty(preview.Chunks);
        Assert.Equal(0, preview.Chunks[0].Index);
        Assert.Equal("Refund Policy", preview.Suggestions.SuggestedTitle);
        Assert.Empty(await catalog.ListDocumentsAsync(collection.Id, "tenant-a", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task PreviewAndDescriptionCounters_CarryNoTenantTag()
    {
        var measurements = new List<(string Instrument, string[] TagKeys, string[] TagValues)>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == LariDiagnostics.ServiceName
                && (instrument.Name.StartsWith("rag.preview.", StringComparison.Ordinal)
                    || instrument.Name.StartsWith("rag.metadata.description.", StringComparison.Ordinal))
                && instrument is System.Diagnostics.Metrics.Counter<long>)
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
        {
            var array = tags.ToArray();
            lock (measurements) measurements.Add((instrument.Name, [.. array.Select(t => t.Key)], [.. array.Select(t => t.Value?.ToString() ?? string.Empty)]));
        });
        listener.Start();

        var catalog = new InMemoryRagCatalogStore();
        var collection = await CreateCollectionAsync(catalog, "tenant-metric-preview");
        var service = CreateService(catalog);
        var preview = await service.CreatePreviewAsync(
            "tenant-metric-preview", collection.Id, "a.md", "text/markdown", 10,
            ToStream("# Title\n\nSome content that is long enough to not warn about being short here."),
            DefaultOptions, TestContext.Current.CancellationToken);
        await service.GenerateDescriptionAsync(
            "tenant-metric-preview", preview.PreviewId, 500, null, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.CreatePreviewAsync(
            "tenant-metric-preview", Guid.NewGuid(), "b.txt", "text/plain", 10, ToStream("x"), DefaultOptions,
            TestContext.Current.CancellationToken).AsTask());

        (string Instrument, string[] TagKeys, string[] TagValues)[] seen;
        lock (measurements) seen = [.. measurements];
        Assert.Contains(seen, m => m.Instrument == "rag.preview.created");
        Assert.Contains(seen, m => m.Instrument == "rag.preview.failed");
        Assert.Contains(seen, m => m.Instrument == "rag.metadata.description.generated");
        // A tenant is never a metric label; the description counter keeps its model tag.
        Assert.All(seen, m =>
        {
            Assert.DoesNotContain("tenant", m.TagKeys);
            Assert.DoesNotContain(m.TagValues, v => v.Contains("tenant-metric", StringComparison.Ordinal));
        });
        Assert.All(seen.Where(m => m.Instrument != "rag.metadata.description.generated"), m => Assert.Empty(m.TagKeys));
    }

    [Fact]
    public async Task CreatePreviewAsync_PassesTheTenantToTheExtractor()
    {
        var catalog = new InMemoryRagCatalogStore();
        var collection = await CreateCollectionAsync(catalog, "tenant-a");
        var extractor = new PassthroughDocumentContentExtractor();
        var service = CreateService(catalog, extractor: extractor);

        await service.CreatePreviewAsync(
            "tenant-a",
            collection.Id,
            "refund-policy.md",
            "text/markdown",
            fileSizeBytes: 128,
            ToStream("# Refund Policy\n\nCustomers can request a refund within thirty days of purchase."),
            DefaultOptions,
            TestContext.Current.CancellationToken);

        Assert.Equal(["tenant-a"], extractor.Tenants);
    }

    [Fact]
    public async Task CreatePreviewAsync_UnknownCollection_ThrowsKeyNotFound()
    {
        var catalog = new InMemoryRagCatalogStore();
        var service = CreateService(catalog);

        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.CreatePreviewAsync(
            "tenant-a",
            Guid.NewGuid(),
            "file.txt",
            "text/plain",
            10,
            ToStream("content"),
            DefaultOptions,
            TestContext.Current.CancellationToken).AsTask());
    }

    [Fact]
    public async Task CreatePreviewAsync_CollectionBelongsToAnotherTenant_ThrowsKeyNotFound()
    {
        var catalog = new InMemoryRagCatalogStore();
        var collection = await CreateCollectionAsync(catalog, "tenant-a");
        var service = CreateService(catalog);

        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.CreatePreviewAsync(
            "tenant-b",
            collection.Id,
            "file.txt",
            "text/plain",
            10,
            ToStream("content"),
            DefaultOptions,
            TestContext.Current.CancellationToken).AsTask());
    }

    [Fact]
    public async Task CreatePreviewAsync_EmptyContent_ThrowsArgumentException()
    {
        var catalog = new InMemoryRagCatalogStore();
        var collection = await CreateCollectionAsync(catalog, "tenant-a");
        var service = CreateService(catalog);

        await Assert.ThrowsAsync<ArgumentException>(() => service.CreatePreviewAsync(
            "tenant-a",
            collection.Id,
            "empty.txt",
            "text/plain",
            0,
            ToStream(string.Empty),
            DefaultOptions,
            TestContext.Current.CancellationToken).AsTask());
    }

    [Fact]
    public async Task CreatePreviewAsync_UsesSameChunkingConfigurationAsRequested()
    {
        var catalog = new InMemoryRagCatalogStore();
        var collection = await CreateCollectionAsync(catalog, "tenant-a");
        var service = CreateService(catalog);
        var text = string.Join(
            "\n\n",
            Enumerable.Range(1, 40).Select(i => $"Paragraph {i} with a handful of distinct filler words each."));

        var smallChunks = await service.CreatePreviewAsync(
            "tenant-a", collection.Id, "a.txt", "text/plain", 10, ToStream(text),
            DefaultOptions with { MaxTokensPerChunk = 10 }, TestContext.Current.CancellationToken);
        var largeChunks = await service.CreatePreviewAsync(
            "tenant-a", collection.Id, "a.txt", "text/plain", 10, ToStream(text),
            DefaultOptions with { MaxTokensPerChunk = 100 }, TestContext.Current.CancellationToken);

        Assert.True(smallChunks.ChunkCount > largeChunks.ChunkCount);
    }

    [Fact]
    public async Task GetPreviewAsync_ExpiredPreview_ReturnsNullAndRemovesEntry()
    {
        var catalog = new InMemoryRagCatalogStore();
        var collection = await CreateCollectionAsync(catalog, "tenant-a");
        var cache = new InMemoryRagDocumentPreviewCache();
        var service = CreateService(catalog, cache, new RagDocumentPreviewSettings { TtlMinutes = -1 });

        var preview = await service.CreatePreviewAsync(
            "tenant-a", collection.Id, "a.md", "text/markdown", 10,
            ToStream("# Title\n\nSome content that is long enough to not warn about being short here."),
            DefaultOptions, TestContext.Current.CancellationToken);

        var fetched = await service.GetPreviewAsync(preview.PreviewId, "tenant-a", TestContext.Current.CancellationToken);

        Assert.Null(fetched);
        Assert.Null(await cache.GetAsync(preview.PreviewId, "tenant-a", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task GetPreviewAsync_DifferentTenant_ReturnsNull()
    {
        var catalog = new InMemoryRagCatalogStore();
        var collection = await CreateCollectionAsync(catalog, "tenant-a");
        var service = CreateService(catalog);

        var preview = await service.CreatePreviewAsync(
            "tenant-a", collection.Id, "a.md", "text/markdown", 10,
            ToStream("# Title\n\nSome content that is long enough to not warn about being short here."),
            DefaultOptions, TestContext.Current.CancellationToken);

        var fetched = await service.GetPreviewAsync(preview.PreviewId, "tenant-b", TestContext.Current.CancellationToken);

        Assert.Null(fetched);
    }

    [Fact]
    public async Task GenerateDescriptionAsync_Success_UpdatesCachedSuggestions()
    {
        var catalog = new InMemoryRagCatalogStore();
        var collection = await CreateCollectionAsync(catalog, "tenant-a");
        var llm = new FakeLlmDescriptionSuggestionService();
        var service = CreateService(catalog, llmDescriptionSuggestions: llm);

        var preview = await service.CreatePreviewAsync(
            "tenant-a", collection.Id, "a.md", "text/markdown", 10,
            ToStream("# Title\n\nSome content that is long enough to not warn about being short here."),
            DefaultOptions, TestContext.Current.CancellationToken);

        var result = await service.GenerateDescriptionAsync(
            "tenant-a", preview.PreviewId, 500, null, TestContext.Current.CancellationToken);

        Assert.Equal("Generated description.", result.Description);
        Assert.Equal(RagDescriptionSource.Llm, result.Source);

        var updated = await service.GetPreviewAsync(preview.PreviewId, "tenant-a", TestContext.Current.CancellationToken);
        Assert.NotNull(updated);
        Assert.Equal("Generated description.", updated!.Suggestions.SuggestedDescription);
        Assert.Equal(RagDescriptionSource.Llm, updated.Suggestions.DescriptionSource);
    }

    [Fact]
    public async Task GenerateDescriptionAsync_UnknownPreview_ThrowsNotFound()
    {
        var catalog = new InMemoryRagCatalogStore();
        var service = CreateService(catalog);

        await Assert.ThrowsAsync<RagPreviewNotFoundException>(() => service.GenerateDescriptionAsync(
            "tenant-a", Guid.NewGuid(), 500, null, TestContext.Current.CancellationToken).AsTask());
    }

    [Fact]
    public async Task GenerateDescriptionAsync_ExpiredPreview_ThrowsExpired()
    {
        var catalog = new InMemoryRagCatalogStore();
        var collection = await CreateCollectionAsync(catalog, "tenant-a");
        var service = CreateService(catalog, settings: new RagDocumentPreviewSettings { TtlMinutes = -1 });

        var preview = await service.CreatePreviewAsync(
            "tenant-a", collection.Id, "a.md", "text/markdown", 10,
            ToStream("# Title\n\nSome content that is long enough to not warn about being short here."),
            DefaultOptions, TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<RagPreviewExpiredException>(() => service.GenerateDescriptionAsync(
            "tenant-a", preview.PreviewId, 500, null, TestContext.Current.CancellationToken).AsTask());
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public async Task CreatePreviewAsync_LlmAvailableAgreesWithTheSettingAndTheChatClient(
        bool enabled, bool clientResolves, bool expected)
    {
        var catalog = new InMemoryRagCatalogStore();
        var collection = await CreateCollectionAsync(catalog, "tenant-a");
        var service = CreateService(
            catalog,
            suggestionSettings: new RagMetadataSuggestionSettings { LlmDescriptionEnabled = enabled },
            llmDescriptionSuggestions: new FakeLlmDescriptionSuggestionService { Available = clientResolves });

        var preview = await service.CreatePreviewAsync(
            "tenant-a", collection.Id, "a.md", "text/markdown", 10,
            ToStream("# Title\n\nSome content that is long enough to not warn about being short here."),
            DefaultOptions, TestContext.Current.CancellationToken);

        Assert.Equal(expected, preview.Suggestions.LlmAvailable);
    }

    [Fact]
    public async Task GenerateDescriptionAsync_Disabled_ThrowsUnavailable()
    {
        var catalog = new InMemoryRagCatalogStore();
        var collection = await CreateCollectionAsync(catalog, "tenant-a");
        var service = CreateService(
            catalog,
            suggestionSettings: new RagMetadataSuggestionSettings { LlmDescriptionEnabled = false });

        var preview = await service.CreatePreviewAsync(
            "tenant-a", collection.Id, "a.md", "text/markdown", 10,
            ToStream("# Title\n\nSome content that is long enough to not warn about being short here."),
            DefaultOptions, TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<LlmDescriptionUnavailableException>(() => service.GenerateDescriptionAsync(
            "tenant-a", preview.PreviewId, 500, null, TestContext.Current.CancellationToken).AsTask());
    }

    [Fact]
    public async Task GenerateDescriptionAsync_InvalidLlmResponse_PropagatesAndDoesNotMutatePreview()
    {
        var catalog = new InMemoryRagCatalogStore();
        var collection = await CreateCollectionAsync(catalog, "tenant-a");
        var llm = new FakeLlmDescriptionSuggestionService
        {
            Handler = _ => throw new LlmDescriptionInvalidException("bad json")
        };
        var service = CreateService(catalog, llmDescriptionSuggestions: llm);

        var preview = await service.CreatePreviewAsync(
            "tenant-a", collection.Id, "a.md", "text/markdown", 10,
            ToStream("# Title\n\nSome content that is long enough to not warn about being short here."),
            DefaultOptions, TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<LlmDescriptionInvalidException>(() => service.GenerateDescriptionAsync(
            "tenant-a", preview.PreviewId, 500, null, TestContext.Current.CancellationToken).AsTask());

        var unchanged = await service.GetPreviewAsync(preview.PreviewId, "tenant-a", TestContext.Current.CancellationToken);
        Assert.Null(unchanged!.Suggestions.SuggestedDescription);
    }

    [Fact]
    public async Task ConsumePreviewAsync_MatchingFileAndOptions_ReturnsExtractedTextAndConsumesOnce()
    {
        var catalog = new InMemoryRagCatalogStore();
        var collection = await CreateCollectionAsync(catalog, "tenant-a");
        var service = CreateService(catalog);
        var bytes = Encoding.UTF8.GetBytes("# Title\n\nSome content that is long enough to not warn about being short here.");

        var preview = await service.CreatePreviewAsync(
            "tenant-a", collection.Id, "a.md", "text/markdown", bytes.Length, new MemoryStream(bytes),
            DefaultOptions, TestContext.Current.CancellationToken);

        var content = await service.ConsumePreviewAsync(
            "tenant-a", collection.Id, preview.PreviewId, bytes, DefaultOptions, TestContext.Current.CancellationToken);

        Assert.Contains("Some content that is long enough", content.Text);

        // Single-use: a second attempt with the exact same inputs must fail,
        // not silently succeed again.
        await Assert.ThrowsAsync<RagPreviewNotFoundException>(() => service.ConsumePreviewAsync(
            "tenant-a", collection.Id, preview.PreviewId, bytes, DefaultOptions, TestContext.Current.CancellationToken).AsTask());
    }

    [Fact]
    public async Task ConsumePreviewAsync_DifferentTenant_ThrowsNotFoundAndLeavesOwnerPreviewConsumable()
    {
        // Tenant B must never be able to index tenant A's
        // preview by guessing/reusing its previewId, and the attempt must not
        // consume tenant A's own copy of the preview.
        var catalog = new InMemoryRagCatalogStore();
        var collection = await CreateCollectionAsync(catalog, "tenant-a");
        var service = CreateService(catalog);
        var bytes = Encoding.UTF8.GetBytes("# Title\n\nSome content that is long enough to not warn about being short here.");

        var preview = await service.CreatePreviewAsync(
            "tenant-a", collection.Id, "a.md", "text/markdown", bytes.Length, new MemoryStream(bytes),
            DefaultOptions, TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<RagPreviewNotFoundException>(() => service.ConsumePreviewAsync(
            "tenant-b", collection.Id, preview.PreviewId, bytes, DefaultOptions,
            TestContext.Current.CancellationToken).AsTask());

        var content = await service.ConsumePreviewAsync(
            "tenant-a", collection.Id, preview.PreviewId, bytes, DefaultOptions, TestContext.Current.CancellationToken);
        Assert.Contains("Some content that is long enough", content.Text);
    }

    [Fact]
    public async Task ConsumePreviewAsync_ReturnsThePageSpansAndTheFullTextOfALongDocument()
    {
        var catalog = new InMemoryRagCatalogStore();
        var collection = await CreateCollectionAsync(catalog, "tenant-a");
        var pageOne = new string('a', 900_000);
        var pageTwo = new string('b', 900_000);
        var spans = new[] { new SourceSpan(1, 0, pageOne.Length), new SourceSpan(2, pageOne.Length, pageOne.Length + pageTwo.Length) };
        var service = CreateService(catalog, extractor: new PagedExtractor(pageOne + pageTwo, spans));
        var bytes = Encoding.UTF8.GetBytes("pdf");

        var preview = await service.CreatePreviewAsync(
            "tenant-a", collection.Id, "a.pdf", "application/pdf", bytes.Length, new MemoryStream(bytes),
            DefaultOptions, TestContext.Current.CancellationToken);
        Assert.True(preview.ContentTruncated);

        var content = await service.ConsumePreviewAsync(
            "tenant-a", collection.Id, preview.PreviewId, bytes, DefaultOptions, TestContext.Current.CancellationToken);

        Assert.Equal(pageOne.Length + pageTwo.Length, content.Text.Length);
        Assert.Equal(spans, content.PageSpans);
    }

    private sealed class PagedExtractor(string text, IReadOnlyList<SourceSpan> spans) : IDocumentContentExtractor
    {
        public Task<DocumentContent> ExtractAsync(
            string tenantId, Stream stream, string fileName, string? contentType, CancellationToken cancellationToken = default)
            => ExtractAsync(stream, fileName, contentType, cancellationToken);

        public Task<DocumentContent> ExtractAsync(
            Stream stream, string fileName, string? contentType, CancellationToken cancellationToken = default)
            => Task.FromResult(new DocumentContent(text) { PageSpans = spans });
    }

    [Fact]
    public async Task ConsumePreviewAsync_UnknownPreview_ThrowsNotFound()
    {
        var catalog = new InMemoryRagCatalogStore();
        var collection = await CreateCollectionAsync(catalog, "tenant-a");
        var service = CreateService(catalog);

        await Assert.ThrowsAsync<RagPreviewNotFoundException>(() => service.ConsumePreviewAsync(
            "tenant-a", collection.Id, Guid.NewGuid(), Encoding.UTF8.GetBytes("x"), DefaultOptions,
            TestContext.Current.CancellationToken).AsTask());
    }

    [Fact]
    public async Task ConsumePreviewAsync_Expired_ThrowsExpiredAndConsumes()
    {
        var catalog = new InMemoryRagCatalogStore();
        var collection = await CreateCollectionAsync(catalog, "tenant-a");
        var service = CreateService(catalog, settings: new RagDocumentPreviewSettings { TtlMinutes = -1 });
        var bytes = Encoding.UTF8.GetBytes("# Title\n\nSome content that is long enough to not warn about being short here.");

        var preview = await service.CreatePreviewAsync(
            "tenant-a", collection.Id, "a.md", "text/markdown", bytes.Length, new MemoryStream(bytes),
            DefaultOptions, TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<RagPreviewExpiredException>(() => service.ConsumePreviewAsync(
            "tenant-a", collection.Id, preview.PreviewId, bytes, DefaultOptions, TestContext.Current.CancellationToken).AsTask());

        // Expiry also consumes the entry — a retry with the same id is "not found", not "expired" again.
        await Assert.ThrowsAsync<RagPreviewNotFoundException>(() => service.ConsumePreviewAsync(
            "tenant-a", collection.Id, preview.PreviewId, bytes, DefaultOptions, TestContext.Current.CancellationToken).AsTask());
    }

    [Fact]
    public async Task ConsumePreviewAsync_DifferentFileBytes_ThrowsMismatch()
    {
        var catalog = new InMemoryRagCatalogStore();
        var collection = await CreateCollectionAsync(catalog, "tenant-a");
        var service = CreateService(catalog);
        var bytes = Encoding.UTF8.GetBytes("# Title\n\nSome content that is long enough to not warn about being short here.");

        var preview = await service.CreatePreviewAsync(
            "tenant-a", collection.Id, "a.md", "text/markdown", bytes.Length, new MemoryStream(bytes),
            DefaultOptions, TestContext.Current.CancellationToken);

        var tamperedBytes = Encoding.UTF8.GetBytes("# Title\n\nA completely different file was swapped in.");
        await Assert.ThrowsAsync<RagPreviewMismatchException>(() => service.ConsumePreviewAsync(
            "tenant-a", collection.Id, preview.PreviewId, tamperedBytes, DefaultOptions,
            TestContext.Current.CancellationToken).AsTask());
    }

    [Fact]
    public async Task ConsumePreviewAsync_DifferentChunkingOptions_ThrowsMismatch()
    {
        var catalog = new InMemoryRagCatalogStore();
        var collection = await CreateCollectionAsync(catalog, "tenant-a");
        var service = CreateService(catalog);
        var bytes = Encoding.UTF8.GetBytes("# Title\n\nSome content that is long enough to not warn about being short here.");

        var preview = await service.CreatePreviewAsync(
            "tenant-a", collection.Id, "a.md", "text/markdown", bytes.Length, new MemoryStream(bytes),
            DefaultOptions, TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<RagPreviewMismatchException>(() => service.ConsumePreviewAsync(
            "tenant-a", collection.Id, preview.PreviewId, bytes, DefaultOptions with { MaxTokensPerChunk = 999 },
            TestContext.Current.CancellationToken).AsTask());
    }

    [Fact]
    public async Task ConsumePreviewAsync_DifferentCollection_ThrowsMismatch()
    {
        var catalog = new InMemoryRagCatalogStore();
        var collectionA = await CreateCollectionAsync(catalog, "tenant-a");
        var collectionB = await CreateCollectionAsync(catalog, "tenant-a");
        var service = CreateService(catalog);
        var bytes = Encoding.UTF8.GetBytes("# Title\n\nSome content that is long enough to not warn about being short here.");

        var preview = await service.CreatePreviewAsync(
            "tenant-a", collectionA.Id, "a.md", "text/markdown", bytes.Length, new MemoryStream(bytes),
            DefaultOptions, TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<RagPreviewMismatchException>(() => service.ConsumePreviewAsync(
            "tenant-a", collectionB.Id, preview.PreviewId, bytes, DefaultOptions,
            TestContext.Current.CancellationToken).AsTask());
    }

    private static DefaultRagDocumentPreviewService CreateService(
        InMemoryRagCatalogStore catalog,
        IRagDocumentPreviewCache? cache = null,
        RagDocumentPreviewSettings? settings = null,
        RagMetadataSuggestionSettings? suggestionSettings = null,
        ILlmDescriptionSuggestionService? llmDescriptionSuggestions = null,
        IDocumentContentExtractor? extractor = null)
        => new(
            catalog,
            extractor ?? new PassthroughDocumentContentExtractor(),
            new DefaultChunkerFactory(),
            new HeuristicMetadataSuggestionService(),
            llmDescriptionSuggestions ?? new FakeLlmDescriptionSuggestionService(),
            cache ?? new InMemoryRagDocumentPreviewCache(),
            settings ?? RagDocumentPreviewSettings.CreateDefault(),
            suggestionSettings ?? RagMetadataSuggestionSettings.CreateDefault());

    private static async Task<RagCollectionRecord> CreateCollectionAsync(
        InMemoryRagCatalogStore catalog,
        string tenantId)
    {
        var now = DateTimeOffset.UtcNow;
        var collection = new RagCollectionRecord
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            Name = "Knowledge",
            Description = string.Empty,
            VectorStoreName = "lari-test",
            EmbeddingDimensions = 2,
            IsEnabled = true,
            CreatedAt = now,
            UpdatedAt = now
        };
        await catalog.UpsertCollectionAsync(collection, TestContext.Current.CancellationToken);
        return collection;
    }

    private static Stream ToStream(string text) => new MemoryStream(Encoding.UTF8.GetBytes(text));

    private sealed class PassthroughDocumentContentExtractor : IDocumentContentExtractor
    {
        public List<string> Tenants { get; } = [];

        public Task<DocumentContent> ExtractAsync(
            string tenantId,
            Stream stream,
            string fileName,
            string? contentType,
            CancellationToken cancellationToken = default)
        {
            Tenants.Add(tenantId);
            return ExtractAsync(stream, fileName, contentType, cancellationToken);
        }

        public async Task<DocumentContent> ExtractAsync(
            Stream stream,
            string fileName,
            string? contentType,
            CancellationToken cancellationToken = default)
        {
            using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
            var text = await reader.ReadToEndAsync(cancellationToken);
            return new DocumentContent(text);
        }
    }

    private sealed class FakeLlmDescriptionSuggestionService : ILlmDescriptionSuggestionService
    {
        public Func<CancellationToken, ValueTask<RagLlmDescriptionResult>>? Handler { get; set; }

        public bool Available { get; set; } = true;

        public ValueTask<bool> IsAvailableAsync(string tenantId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Available);

        public ValueTask<RagLlmDescriptionResult> GenerateAsync(
            string tenantId,
            string extractedText,
            string suggestedTitle,
            IReadOnlyList<string> suggestedKeywords,
            int maxCharacters,
            string? language,
            int maxInputTokens,
            CancellationToken cancellationToken = default)
            => Handler is not null
                ? Handler(cancellationToken)
                : ValueTask.FromResult(new RagLlmDescriptionResult(
                    "Generated description.", 0.9, ["evidence one"], "test-model", 10, 5));
    }
}

using Lari.AI.Core.Documents.Domain;
using Lari.AI.Core.Documents.Ports;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Retrieval.Application;
using Xunit;

namespace Lari.AI.Runtime.Tests.Utilities.Domain;

/// <summary>
/// R4.1: the batch import service
/// parses each file with the matching <see cref="IDocumentParser"/> and drives
/// chunking/embedding/indexing through <see cref="IRagManagementService"/> with
/// the requested <see cref="ChunkingOptions"/>. Per-file results isolate
/// failures; an unavailable semantic strategy falls back to the default (R4.3).
/// </summary>
public class ImportDocumentsServiceTests
{
    [Fact]
    public async Task ImportAsync_SingleFile_UsesParserAndOptions_ReturnsSuccess()
    {
        var collectionId = Guid.NewGuid();
        var parser = new StubParser("Hello world content");
        var management = new StubManagement
        {
            Document = CreateDocument(collectionId, ["a", "b"])
        };
        var service = new DefaultImportDocumentsService(management, [parser]);
        var options = new ChunkingOptions
        {
            Strategy = ChunkingStrategyKind.MarkdownAware,
            MaxTokensPerChunk = 300,
            OverlapTokens = 10
        };

        var results = await service.ImportAsync(
            collectionId,
            "acme",
            [new RagImportItem("notes.txt", "text/plain", "Hello world content")],
            options,
            TestContext.Current.CancellationToken);

        var result = Assert.Single(results);
        Assert.True(result.Succeeded);
        Assert.Equal(management.Document.Id, result.DocumentId);
        Assert.Equal(2, result.ChunkCount);
        Assert.Null(result.Error);
        Assert.Null(result.Warning);
        Assert.Equal(1, parser.CallCount);

        var added = Assert.Single(management.Added);
        Assert.Equal("Hello world content", added.Command.Content);
        Assert.Equal("notes", added.Command.Title);
        Assert.Equal("text/plain", added.Command.ContentType);
        Assert.Equal(options, added.Options);
    }

    [Fact]
    public async Task ImportAsync_AlreadyExtractedContent_DoesNotParseItAgain()
    {
        var parser = new StubParser("this parser must not be called", ".pdf");
        var management = new StubManagement
        {
            Document = CreateDocument(Guid.NewGuid(), ["chunk-1"])
        };
        var service = new DefaultImportDocumentsService(management, [parser]);

        await service.ImportAsync(
            Guid.NewGuid(),
            "acme",
            [new RagImportItem(
                "report.pdf",
                "application/pdf",
                "Extracted PDF text",
                ContentSize: 42,
                ContentAlreadyExtracted: true)],
            new ChunkingOptions(),
            TestContext.Current.CancellationToken);

        Assert.Equal(0, parser.CallCount);
        var command = Assert.Single(management.Added).Command;
        Assert.Equal("Extracted PDF text", command.Content);
        Assert.Equal(42, command.FileSizeBytes);
        Assert.Equal(1, command.LineCount);
    }

    [Fact]
    public async Task ImportAsync_SelectsParserByExtension()
    {
        var pdfParser = new StubParser("pdf text", ".pdf");
        var txtParser = new StubParser("txt text", ".txt");
        var management = new StubManagement
        {
            Document = CreateDocument(Guid.NewGuid(), ["p"])
        };
        var service = new DefaultImportDocumentsService(management, [pdfParser, txtParser]);

        await service.ImportAsync(
            Guid.NewGuid(),
            "acme",
            [new RagImportItem("report.pdf", "application/pdf", "pdf text")],
            new ChunkingOptions(),
            TestContext.Current.CancellationToken);

        Assert.Equal(1, pdfParser.CallCount);
        Assert.Equal(0, txtParser.CallCount);
    }

    [Fact]
    public async Task ImportAsync_MultiFile_OneUnsupportedExtension_FailsOnlyThatFile()
    {
        var parser = new StubParser("content", ".md");
        var management = new StubManagement
        {
            Document = CreateDocument(Guid.NewGuid(), ["c"])
        };
        var service = new DefaultImportDocumentsService(management, [parser]);

        var results = await service.ImportAsync(
            Guid.NewGuid(),
            "acme",
            [
                new RagImportItem("ok.md", "text/markdown", "content"),
                new RagImportItem("data.csv", "text/csv", "x")
            ],
            new ChunkingOptions(),
            TestContext.Current.CancellationToken);

        Assert.Equal(2, results.Count);
        Assert.True(results[0].Succeeded);
        Assert.False(results[1].Succeeded);
        Assert.Contains("No parser is available for '.csv' files.", results[1].Error);
        Assert.Single(management.Added);
    }

    [Fact]
    public async Task ImportAsync_EmptyExtractedText_ReturnsPerFileError()
    {
        var management = new StubManagement();
        var service = new DefaultImportDocumentsService(
            management,
            [new StubParser("   \n ")]);

        var results = await service.ImportAsync(
            Guid.NewGuid(),
            "acme",
            [new RagImportItem("blank.txt", "text/plain", "   \n ")],
            new ChunkingOptions(),
            TestContext.Current.CancellationToken);

        var result = Assert.Single(results);
        Assert.False(result.Succeeded);
        Assert.Contains("no extractable content", result.Error);
        Assert.Empty(management.Added);
    }

    [Fact]
    public async Task ImportAsync_AFileWhoseContentTheCollectionAlreadyHolds_IsReportedAsADuplicate_AndTheOtherFilesStillImport()
    {
        var collectionId = Guid.NewGuid();
        var existingId = Guid.NewGuid();
        var management = new StubManagement
        {
            Document = CreateDocument(collectionId, ["a"]),
            DuplicateContent = "same text",
            DuplicateOfDocumentId = existingId
        };
        var service = new DefaultImportDocumentsService(management, [new StubParser("same text")]);

        var results = await service.ImportAsync(
            collectionId,
            "acme",
            [
                new RagImportItem("a.txt", "text/plain", "same text", ContentAlreadyExtracted: true),
                new RagImportItem("b.txt", "text/plain", "other text", ContentAlreadyExtracted: true)
            ],
            new ChunkingOptions(),
            TestContext.Current.CancellationToken);

        Assert.False(results[0].Succeeded);
        Assert.Equal("rag_document_duplicate", results[0].Code);
        Assert.Equal(existingId, results[0].ExistingDocumentId);
        Assert.Contains(existingId.ToString(), results[0].Error, StringComparison.Ordinal);
        Assert.True(results[1].Succeeded);
    }

    [Fact]
    public async Task ImportAsync_ManagementFailure_ReturnsPerFileError()
    {
        var management = new StubManagement { ThrowOnAdd = true };
        var service = new DefaultImportDocumentsService(
            management,
            [new StubParser("content")]);

        var results = await service.ImportAsync(
            Guid.NewGuid(),
            "acme",
            [new RagImportItem("doc.txt", "text/plain", "content")],
            new ChunkingOptions(),
            TestContext.Current.CancellationToken);

        var result = Assert.Single(results);
        Assert.False(result.Succeeded);
        Assert.Contains("boom", result.Error);
        Assert.Null(result.DocumentId);
    }

    [Fact]
    public async Task ImportAsync_SemanticStrategyUnavailable_FallsBackToDefaultWithWarning()
    {
        var management = new StubManagement
        {
            Document = CreateDocument(Guid.NewGuid(), ["x"]),
            ThrowNotSupportedOnFirstOptionsCall = true
        };
        var service = new DefaultImportDocumentsService(
            management,
            [new StubParser("content")]);

        var results = await service.ImportAsync(
            Guid.NewGuid(),
            "acme",
            [new RagImportItem("doc.txt", "text/plain", "content")],
            new ChunkingOptions
            {
                Strategy = ChunkingStrategyKind.SemanticSimilarity,
                MaxTokensPerChunk = 250,
                OverlapTokens = 5
            },
            TestContext.Current.CancellationToken);

        var result = Assert.Single(results);
        Assert.True(result.Succeeded);
        Assert.NotNull(result.Warning);
        Assert.Contains("requires an embedding generator", result.Warning);
        Assert.Contains("Falling back to the default chunking strategy", result.Warning);
        Assert.Equal(2, management.OptionsCalls);
        Assert.Single(management.Added);

        var retried = management.Added[0].Options!;
        Assert.Equal(ChunkingStrategyKind.MarkdownAware, retried.Strategy);
        Assert.Equal(250, retried.MaxTokensPerChunk);
        Assert.Equal(5, retried.OverlapTokens);
    }

    [Fact]
    public async Task ImportAsync_NoItems_Throws()
    {
        var service = new DefaultImportDocumentsService(new StubManagement(), []);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.ImportAsync(
                Guid.NewGuid(),
                "acme",
                [],
                new ChunkingOptions(),
                TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ImportAsync_MissingExtension_ReturnsPerFileError()
    {
        var service = new DefaultImportDocumentsService(
            new StubManagement(),
            [new StubParser("content")]);

        var results = await service.ImportAsync(
            Guid.NewGuid(),
            "acme",
            [new RagImportItem("README", "text/plain", "content")],
            new ChunkingOptions(),
            TestContext.Current.CancellationToken);

        var result = Assert.Single(results);
        Assert.False(result.Succeeded);
        Assert.Contains("must include an extension", result.Error);
    }

    [Fact]
    public async Task ImportAsync_OverBatchLimit_Throws()
    {
        var service = new DefaultImportDocumentsService(
            new StubManagement(),
            [new StubParser("content")],
            new StubImportSettingsStore(
                RagImportSettings.CreateDefault("acme") with
                {
                    MaxUploadBatchSize = 2
                }));

        var exception = await Assert.ThrowsAsync<ArgumentException>(() =>
            service.ImportAsync(
                Guid.NewGuid(),
                "acme",
                [
                    new RagImportItem("a.txt", "text/plain", "a"),
                    new RagImportItem("b.txt", "text/plain", "b"),
                    new RagImportItem("c.txt", "text/plain", "c")
                ],
                new ChunkingOptions(),
                TestContext.Current.CancellationToken));

        Assert.Contains("maximum of 2 documents", exception.Message);
    }

    [Fact]
    public async Task ImportAsync_DisallowedExtension_ReturnsPerFileError()
    {
        var management = new StubManagement
        {
            Document = CreateDocument(Guid.NewGuid(), ["x"])
        };
        var service = new DefaultImportDocumentsService(
            management,
            [new StubParser("content")],
            new StubImportSettingsStore(
                RagImportSettings.CreateDefault("acme") with
                {
                    AllowedExtensions = [".txt", ".md"]
                }));

        var results = await service.ImportAsync(
            Guid.NewGuid(),
            "acme",
            [new RagImportItem("report.pdf", "application/pdf", "content")],
            new ChunkingOptions(),
            TestContext.Current.CancellationToken);

        var result = Assert.Single(results);
        Assert.False(result.Succeeded);
        Assert.Contains("'.pdf' extension is not allowed", result.Error);
        Assert.Empty(management.Added);
    }

    [Fact]
    public async Task ImportAsync_ExtensionCheck_IsCaseInsensitive()
    {
        var management = new StubManagement
        {
            Document = CreateDocument(Guid.NewGuid(), ["x"])
        };
        var service = new DefaultImportDocumentsService(
            management,
            [new StubParser("content", ".PDF")],
            new StubImportSettingsStore(
                RagImportSettings.CreateDefault("acme") with
                {
                    AllowedExtensions = [".pdf"]
                }));

        var results = await service.ImportAsync(
            Guid.NewGuid(),
            "acme",
            [new RagImportItem("report.PDF", "application/pdf", "content")],
            new ChunkingOptions(),
            TestContext.Current.CancellationToken);

        var result = Assert.Single(results);
        Assert.True(result.Succeeded);
        Assert.Single(management.Added);
    }

    [Fact]
    public async Task ImportAsync_OversizedFile_ReturnsPerFileError()
    {
        var management = new StubManagement();
        var service = new DefaultImportDocumentsService(
            management,
            [new StubParser("content")],
            new StubImportSettingsStore(
                RagImportSettings.CreateDefault("acme") with
                {
                    MaxFileSizeMb = 1
                }));

        var results = await service.ImportAsync(
            Guid.NewGuid(),
            "acme",
            [new RagImportItem("big.txt", "text/plain", "content", ContentSize: 2 * 1024 * 1024)],
            new ChunkingOptions(),
            TestContext.Current.CancellationToken);

        var result = Assert.Single(results);
        Assert.False(result.Succeeded);
        Assert.Contains("exceeds the maximum size of 1 MB", result.Error);
        Assert.Empty(management.Added);
    }

    [Fact]
    public async Task ImportAsync_FileWithinSizeLimit_Succeeds()
    {
        var management = new StubManagement
        {
            Document = CreateDocument(Guid.NewGuid(), ["x"])
        };
        var service = new DefaultImportDocumentsService(
            management,
            [new StubParser("content")],
            new StubImportSettingsStore(
                RagImportSettings.CreateDefault("acme") with
                {
                    MaxFileSizeMb = 1
                }));

        var results = await service.ImportAsync(
            Guid.NewGuid(),
            "acme",
            [new RagImportItem("small.txt", "text/plain", "content", ContentSize: 100 * 1024)],
            new ChunkingOptions(),
            TestContext.Current.CancellationToken);

        var result = Assert.Single(results);
        Assert.True(result.Succeeded);
        Assert.Single(management.Added);
    }

    [Fact]
    public async Task ImportAsync_WithoutSettingsStore_UsesDefaultSettings()
    {
        var management = new StubManagement
        {
            Document = CreateDocument(Guid.NewGuid(), ["x"])
        };
        var service = new DefaultImportDocumentsService(
            management,
            [new StubParser("content")]);

        var results = await service.ImportAsync(
            Guid.NewGuid(),
            "acme",
            [
                new RagImportItem("a.txt", "text/plain", "a"),
                new RagImportItem("b.txt", "text/plain", "b"),
                new RagImportItem("c.txt", "text/plain", "c")
            ],
            new ChunkingOptions(),
            TestContext.Current.CancellationToken);

        Assert.All(results, result => Assert.True(result.Succeeded));
        Assert.Equal(3, management.Added.Count);
    }

    private static RagDocumentRecord CreateDocument(
        Guid collectionId,
        IReadOnlyList<string> chunkIds)
    {
        var now = DateTimeOffset.UtcNow;
        return new RagDocumentRecord(
            Guid.NewGuid(),
            "acme",
            collectionId,
            "notes",
            string.Empty,
            [],
            3,
            "notes.txt",
            "text/plain",
            "content",
            RagDocumentStatus.Ready,
            chunkIds,
            null,
            now,
            now);
    }

    private sealed class StubParser : IDocumentParser
    {
        private readonly string _text;
        private readonly string _extension;

        public StubParser(string text, string extension = ".txt")
        {
            _text = text;
            _extension = extension;
        }

        public int CallCount { get; private set; }

        public bool CanParse(string extension)
            => extension.Equals(_extension, StringComparison.OrdinalIgnoreCase);

        public Task<DocumentContent> ParseAsync(
            Stream stream,
            string fileName,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(new DocumentContent(_text));
        }
    }

    private sealed class StubManagement : IRagManagementService
    {
        public List<(SaveRagDocumentCommand Command, ChunkingOptions? Options)> Added { get; } = [];
        public int OptionsCalls { get; private set; }
        public bool ThrowNotSupportedOnFirstOptionsCall { get; init; }
        public bool ThrowOnAdd { get; init; }
        public string? DuplicateContent { get; init; }
        public Guid DuplicateOfDocumentId { get; init; }
        public RagDocumentRecord Document { get; init; } = default!;

        public ValueTask<RagDocumentRecord> AddDocumentAsync(
            Guid collectionId,
            string tenantId,
            SaveRagDocumentCommand command,
            CancellationToken cancellationToken = default)
        {
            if (ThrowOnAdd)
            {
                throw new InvalidOperationException("boom");
            }

            Added.Add((command, null));
            return ValueTask.FromResult(Document);
        }

        public ValueTask<RagDocumentRecord> AddDocumentAsync(
            Guid collectionId,
            string tenantId,
            SaveRagDocumentCommand command,
            ChunkingOptions? chunkingOptions,
            CancellationToken cancellationToken = default)
        {
            OptionsCalls++;
            if (DuplicateContent is not null && command.Content == DuplicateContent)
            {
                throw new RagDuplicateDocumentException(
                    collectionId, "hash", DuplicateOfDocumentId, "Existing", RagDocumentStatus.Ready);
            }

            if (ThrowOnAdd)
            {
                throw new InvalidOperationException("boom");
            }

            if (ThrowNotSupportedOnFirstOptionsCall && OptionsCalls == 1)
            {
                throw new NotSupportedException(
                    "SemanticSimilarity chunking requires an embedding generator.");
            }

            Added.Add((command, chunkingOptions));
            return ValueTask.FromResult(Document);
        }

        public ValueTask<RagCollectionRecord> CreateCollectionAsync(
            string tenantId, SaveRagCollectionCommand command, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public ValueTask<RagCollectionRecord?> UpdateCollectionAsync(
            Guid id, string tenantId, SaveRagCollectionCommand command, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public ValueTask<bool> DeleteCollectionAsync(
            Guid id, string tenantId, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public ValueTask<RagDocumentRecord?> UpdateDocumentAsync(
            Guid id, string tenantId, SaveRagDocumentCommand command, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public ValueTask<RagDocumentRecord?> UpdateDocumentAsync(
            Guid id, string tenantId, SaveRagDocumentCommand command, ChunkingOptions? chunkingOptions, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public ValueTask<int> ReconcileDeletionsAsync(string tenantId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(0);

        public ValueTask<bool> DeleteDocumentAsync(
            Guid id, string tenantId, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public ValueTask<IReadOnlyList<RagQueryResult>> SearchAsync(
            Guid collectionId, string tenantId, string query, int limit = 5, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public ValueTask<IReadOnlyList<RagQueryResult>> SearchCollectionAsync(
            string collectionName, string tenantId, string query, int limit = 5, AgentId? agentId = null, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public ValueTask<(RagDocumentRecord Document, IReadOnlyList<RagQueryResult> Results)> SearchDocumentAsync(
            Guid documentId, string tenantId, string query, int limit = 5, AgentId? agentId = null, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
    }

    private sealed class StubImportSettingsStore : IRagImportSettingsStore
    {
        private readonly RagImportSettings _settings;

        public StubImportSettingsStore(RagImportSettings settings)
            => _settings = settings;

        public ValueTask<RagImportSettings> GetAsync(
            string tenantId,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(_settings);

        public ValueTask UpsertAsync(
            RagImportSettings settings,
            CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
    }
}

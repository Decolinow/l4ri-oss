using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Persistence.MongoDB.Rag;
using MongoDB.Bson;
using MongoDB.Driver;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>The extracted text of a document is stored apart from its record, and rows that hold it inline stay readable.</summary>
public sealed class MongoRagDocumentContentTests : IAsyncLifetime
{
    private readonly string _tenant = $"tenant-{Guid.NewGuid():N}";
    private readonly Guid _collection = Guid.NewGuid();
    private IMongoDatabase? _database;
    private MongoRagCatalogStore _store = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_rag_content"));
        if (_database is null)
        {
            return;
        }

        _store = new MongoRagCatalogStore(_database);
        if (!await IntegrationInfrastructure.TryRunMongoMigrationAsync(() => _store.MigrateAsync(CancellationToken.None)))
        {
            _database = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_database is not null)
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(_database);
        }
    }

    [Fact]
    public async Task Record_DoesNotHoldTheText_AndEveryReadReturnsIt()
    {
        Assert.SkipWhen(_database is null, "MongoDB is not available.");
        var document = Document("the new text") with { PreviousVersion = Document("the old text") };

        await _store.UpsertDocumentAsync(document, Token);

        var stored = (await Records()).Single();
        Assert.Equal(string.Empty, stored["Content"].AsString);
        Assert.Equal(string.Empty, stored["PreviousVersion"]["Content"].AsString);
        var loaded = (await _store.GetDocumentAsync(document.Id, _tenant, Token))!;
        Assert.Equal("the new text", loaded.Content);
        Assert.Equal("the old text", loaded.PreviousVersion!.Content);
        Assert.Equal("the new text", (await _store.ListDocumentsAsync(_collection, _tenant, Token)).Single().Content);
        Assert.Equal(
            "the old text",
            (await _store.ListDocumentsByStatusAsync(_tenant, RagDocumentStatus.Processing, 10, Token)).Single().PreviousVersion!.Content);
        var claimed = await _store.TryClaimDocumentAsync(
            document.Id, _tenant, "worker", DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1), Token);
        Assert.Equal("the new text", claimed!.Content);
        Assert.Equal(string.Empty, (await _store.ListDocumentSummariesAsync(_collection, _tenant, Token)).Single().Content);
    }

    [Fact]
    public async Task RowWithInlineText_ReadsAsItIs_AndTheNextWriteMovesTheText()
    {
        Assert.SkipWhen(_database is null, "MongoDB is not available.");
        var legacy = Document("inline text") with { PreviousVersion = Document("inline previous") };
        await _database!.GetCollection<BsonDocument>("rag_documents").InsertOneAsync(legacy.ToBsonDocument(), cancellationToken: Token);

        var loaded = (await _store.GetDocumentAsync(legacy.Id, _tenant, Token))!;

        Assert.Equal("inline text", loaded.Content);
        Assert.Equal("inline previous", loaded.PreviousVersion!.Content);
        Assert.Equal("inline text", (await _store.ListDocumentsAsync(_collection, _tenant, Token)).Single().Content);

        await _store.UpsertDocumentAsync(loaded, Token);

        Assert.Equal(string.Empty, (await Records()).Single()["Content"].AsString);
        Assert.Equal("inline text", (await _store.GetDocumentAsync(legacy.Id, _tenant, Token))!.Content);
    }

    [Fact]
    public async Task ReplaceAndDeletes_LeaveNoTextBehind()
    {
        Assert.SkipWhen(_database is null, "MongoDB is not available.");
        var first = Document("one") with { PreviousVersion = Document("zero") };
        await _store.UpsertDocumentAsync(first, Token);
        await _store.UpsertDocumentAsync(first with { Content = "two", PreviousVersion = null }, Token);
        Assert.Equal(["two"], await Texts());

        Assert.True(await _store.DeleteDocumentAsync(first.Id, _tenant, Token));
        Assert.Empty(await Texts());

        await _store.UpsertDocumentAsync(Document("three"), Token);
        await _store.DeleteCollectionAsync(_collection, _tenant, Token);
        Assert.Empty(await Texts());
    }

    [Fact]
    public async Task RefusedWrite_LeavesNoTextBehind_AndKeepsTheStoredOne()
    {
        Assert.SkipWhen(_database is null, "MongoDB is not available.");
        var first = Document("same") with { ContentHash = "h" };
        await _store.UpsertDocumentAsync(first, Token);

        await Assert.ThrowsAsync<RagDuplicateDocumentException>(
            async () => await _store.UpsertDocumentAsync(Document("same") with { ContentHash = "h" }, Token));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            async () => await _store.UpsertDocumentAsync(first with { TenantId = "other", ContentHash = null }, Token));

        Assert.Equal(["same"], await Texts());
        Assert.Equal("same", (await _store.GetDocumentAsync(first.Id, _tenant, Token))!.Content);
    }

    private RagDocumentRecord Document(string content)
    {
        var now = DateTimeOffset.UtcNow;
        return new RagDocumentRecord(
            Guid.NewGuid(), _tenant, _collection, "t", string.Empty, [], 3, "t.txt", "text/plain", content,
            RagDocumentStatus.Processing, [], null, now, now);
    }

    private async Task<List<BsonDocument>> Records()
        => await _database!.GetCollection<BsonDocument>("rag_documents").Find(new BsonDocument()).ToListAsync(Token);

    private async Task<string[]> Texts()
        => (await _database!.GetCollection<BsonDocument>("rag_document_contents").Find(new BsonDocument()).ToListAsync(Token))
            .Select(row => row["Content"].AsString)
            .Order()
            .ToArray();
}

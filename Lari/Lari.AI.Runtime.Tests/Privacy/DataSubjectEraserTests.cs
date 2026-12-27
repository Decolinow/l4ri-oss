using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Privacy;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Privacy;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Privacy;

public sealed class DataSubjectEraserTests
{
    private const string Tenant = "tenant-a";
    private const string Subject = "subject";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly InMemoryChatStore _sessions = new();
    private readonly InMemoryRagCatalogStore _catalog = new();
    private readonly Mock<IMemoryService> _memory = new();
    private readonly Mock<IRagManagementService> _documents = new();
    private readonly Guid _collection = Guid.CreateVersion7();

    public DataSubjectEraserTests()
    {
        _memory.Setup(m => m.DeleteAllForUserAsync(Tenant, Subject, It.IsAny<CancellationToken>())).ReturnsAsync(3);
        _documents.Setup(d => d.DeleteDocumentAsync(It.IsAny<Guid>(), Tenant, It.IsAny<CancellationToken>()))
            .Returns((Guid id, string tenant, CancellationToken ct) => _catalog.DeleteDocumentAsync(id, tenant, ct));
    }

    [Fact]
    public async Task Media_of_the_subject_is_erased_and_a_store_that_fails_is_named()
    {
        var media = new Mock<IDataSubjectMediaStore>();
        media.Setup(m => m.DeleteAllForUserAsync(Tenant, Subject, It.IsAny<CancellationToken>())).ReturnsAsync(2);

        var erased = await new DataSubjectEraser(media: media.Object).EraseAsync(new(Tenant, Subject), Ct);

        Assert.Equal(2, erased.MediaDeleted);
        Assert.True(erased.Complete);

        media.Setup(m => m.DeleteAllForUserAsync(Tenant, Subject, It.IsAny<CancellationToken>())).ThrowsAsync(new IOException());
        var failed = await new DataSubjectEraser(media: media.Object).EraseAsync(new(Tenant, Subject), Ct);

        Assert.False(failed.Complete);
        Assert.Contains(failed.Failures, line => line.StartsWith("media:", StringComparison.Ordinal));
        Assert.Contains((await new DataSubjectEraser().EraseAsync(new(Tenant, Subject), Ct)).NotReached,
            line => line.StartsWith("uploaded and generated media:", StringComparison.Ordinal));
    }

    private DataSubjectEraser Eraser() => new(_memory.Object, _sessions, _catalog, _documents.Object);

    private async Task<Guid> SessionAsync(string userId, string tenantId = Tenant)
    {
        var id = Guid.CreateVersion7();
        await _sessions.UpsertAsync(new ChatSession(id, tenantId, DateTimeOffset.UtcNow, userId), Ct);
        return id;
    }

    private async Task<Guid> DocumentAsync(string? uploadedBy)
    {
        await _catalog.UpsertCollectionAsync(
            new RagCollectionRecord { Id = _collection, TenantId = Tenant, Name = "docs", VectorStoreName = "docs" }, Ct);
        var id = Guid.CreateVersion7();
        await _catalog.UpsertDocumentAsync(
            new RagDocumentRecord(id, Tenant, _collection, "t", "", [], 1, "f.txt", "text/plain", "x",
                RagDocumentStatus.Ready, [], null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)
            { RequestedByUserId = uploadedBy },
            Ct);
        return id;
    }

    [Fact]
    public async Task Erases_memories_every_conversation_and_named_documents_of_the_subject_only()
    {
        var mine = new List<Guid>();
        for (var i = 0; i < 105; i++) mine.Add(await SessionAsync(Subject));
        var other = await SessionAsync("someone-else");
        var otherTenant = await SessionAsync(Subject, "tenant-b");
        var named = await DocumentAsync("admin");
        var uploaded = await DocumentAsync(Subject);
        var unrelated = await DocumentAsync("admin");

        var result = await Eraser().EraseAsync(new(Tenant, Subject) { DocumentIds = [named] }, Ct);

        Assert.True(result.Complete);
        Assert.Equal((3, 105, 1), (result.MemoriesDeleted, result.ConversationsDeleted, result.DocumentsDeleted));
        Assert.Equal([uploaded], result.KeptUploadedDocumentIds);
        Assert.Empty(await _sessions.ListAsync(Tenant, Subject, cancellationToken: Ct));
        Assert.NotNull(await _sessions.GetAsync(other, Tenant, Ct));
        Assert.NotNull(await _sessions.GetAsync(otherTenant, "tenant-b", Ct));
        Assert.Null(await _catalog.GetDocumentAsync(named, Tenant, Ct));
        Assert.NotNull(await _catalog.GetDocumentAsync(uploaded, Tenant, Ct));
        Assert.NotNull(await _catalog.GetDocumentAsync(unrelated, Tenant, Ct));
    }

    [Fact]
    public async Task Uploaded_documents_are_erased_when_asked()
    {
        var uploaded = await DocumentAsync(Subject);

        var result = await Eraser().EraseAsync(new(Tenant, Subject) { IncludeUploadedDocuments = true }, Ct);

        Assert.Equal(1, result.DocumentsDeleted);
        Assert.Empty(result.KeptUploadedDocumentIds);
        Assert.Null(await _catalog.GetDocumentAsync(uploaded, Tenant, Ct));
    }

    [Fact]
    public async Task A_failing_store_is_reported_without_its_message_and_the_others_are_still_erased()
    {
        _memory.Setup(m => m.DeleteAllForUserAsync(Tenant, Subject, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("secret text"));
        // The delete is accepted but the record stays, as when a chunk store is down.
        _documents.Setup(d => d.DeleteDocumentAsync(It.IsAny<Guid>(), Tenant, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var session = await SessionAsync(Subject);
        var stuck = await DocumentAsync("admin");

        var result = await Eraser().EraseAsync(new(Tenant, Subject) { DocumentIds = [stuck] }, Ct);

        Assert.False(result.Complete);
        Assert.Equal(2, result.Failures.Count);
        Assert.DoesNotContain(result.Failures, failure => failure.Contains("secret text"));
        Assert.Equal(1, result.ConversationsDeleted);
        Assert.Equal(0, result.DocumentsDeleted);
        Assert.Null(await _sessions.GetAsync(session, Tenant, Ct));
    }

    [Fact]
    public async Task A_missing_store_is_named_as_not_reached()
    {
        var result = await new DataSubjectEraser().EraseAsync(new(Tenant, Subject), Ct);

        Assert.True(result.Complete);
        Assert.Contains(result.NotReached, line => line.StartsWith("memory:", StringComparison.Ordinal));
        Assert.Contains(result.NotReached, line => line.StartsWith("conversations:", StringComparison.Ordinal));
        Assert.Contains(result.NotReached, line => line.StartsWith("knowledge base", StringComparison.Ordinal));
    }
}

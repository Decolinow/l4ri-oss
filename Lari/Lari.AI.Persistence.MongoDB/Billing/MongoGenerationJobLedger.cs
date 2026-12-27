using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Billing;

/// <summary>
/// The document stored in <c>lari_generation_jobs</c>: the job plus its key (<c>tenant|provider|request id</c>, upper-cased in the first two parts),
/// which makes a second registration of the same job a duplicate-key error that the store ignores.
/// </summary>
public sealed record MongoGenerationJobDocument(
    string Id,
    string TenantId,
    string ProviderName,
    string ProviderRequestId,
    string Kind,
    string? ModelId,
    int? InputImages,
    DateTimeOffset SubmittedAt,
    GenerationJobLedgerState State,
    DateTimeOffset? FetchedAt,
    decimal? Quantity = null,
    string? ProtectedProviderData = null,
    string? ProviderDataIv = null,
    DateTimeOffset? ExpiresAt = null,
    string? Variant = null)
{
    /// <summary>The document of a job.</summary>
    public static MongoGenerationJobDocument From(GenerationJobRecord job)
        => new(
            KeyOf(job.TenantId, job.ProviderName, job.ProviderRequestId), job.TenantId, job.ProviderName, job.ProviderRequestId, job.Kind,
            job.ModelId, job.InputImages, job.SubmittedAt, job.State, job.FetchedAt,
            job.Quantity, job.ProtectedProviderData, job.ProviderDataIv, job.ExpiresAt, job.Variant);

    /// <summary>The job of a document.</summary>
    /// <remarks>A document written before the quantity and the provider data existed reads them as <see langword="null"/>.</remarks>
    public GenerationJobRecord ToRecord()
        => new GenerationJobRecord(
            TenantId, ProviderName, ProviderRequestId, Kind, ModelId, InputImages, SubmittedAt, State, FetchedAt,
            Quantity, ProtectedProviderData, ProviderDataIv, ExpiresAt, Variant).WithoutExpiredProviderData(DateTimeOffset.UtcNow);

    /// <summary>The document id of a job.</summary>
    public static string KeyOf(string tenantId, string providerName, string requestId)
        => $"{tenantId.ToUpperInvariant()}|{providerName.ToUpperInvariant()}|{requestId}";
}

/// <summary>Durable <see cref="IGenerationJobLedger"/> over the <c>lari_generation_jobs</c> collection.</summary>
public sealed class MongoGenerationJobLedger(IMongoDatabase database) : IGenerationJobLedger, IMongoCollectionMigration
{
    private readonly IMongoCollection<MongoGenerationJobDocument> _jobs = database.GetCollection<MongoGenerationJobDocument>("lari_generation_jobs");

    /// <inheritdoc/>
    /// <remarks>
    /// Creates the index that lists the pending jobs of a tenant by submission time, the one the sweep lists pending jobs of every tenant by,
    /// and the one that finds expired provider data. The new fields need no migration: an older document simply lacks them.
    /// </remarks>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        var keys = Builders<MongoGenerationJobDocument>.IndexKeys;
        await _jobs.Indexes.CreateManyAsync(
            [
                new CreateIndexModel<MongoGenerationJobDocument>(
                    keys.Ascending(j => j.TenantId).Ascending(j => j.State).Ascending(j => j.SubmittedAt),
                    new CreateIndexOptions { Name = "ix_tenant_state_submitted" }),
                new CreateIndexModel<MongoGenerationJobDocument>(
                    keys.Ascending(j => j.State).Ascending(j => j.SubmittedAt),
                    new CreateIndexOptions { Name = "ix_state_submitted" }),
                new CreateIndexModel<MongoGenerationJobDocument>(
                    keys.Ascending(j => j.ExpiresAt),
                    new CreateIndexOptions<MongoGenerationJobDocument>
                    {
                        Name = "ix_provider_data_expires",
                        PartialFilterExpression = Builders<MongoGenerationJobDocument>.Filter.Exists(j => j.ProtectedProviderData)
                    })
            ],
            cancellationToken);
    }

    /// <inheritdoc/>
    public async ValueTask RegisterAsync(GenerationJobRecord job, CancellationToken cancellationToken = default)
    {
        try
        {
            await _jobs.InsertOneAsync(MongoGenerationJobDocument.From(job), cancellationToken: cancellationToken);
        }
        catch (MongoWriteException exception) when (exception.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            // Already registered: the first record wins.
        }
    }

    /// <inheritdoc/>
    public async ValueTask<GenerationJobRecord?> GetAsync(
        string tenantId, string providerName, string providerRequestId, CancellationToken cancellationToken = default)
    {
        var id = MongoGenerationJobDocument.KeyOf(tenantId, providerName, providerRequestId);
        var document = await _jobs.Find(j => j.Id == id).FirstOrDefaultAsync(cancellationToken);
        return document?.ToRecord();
    }

    /// <inheritdoc/>
    public ValueTask<bool> MarkFetchedAsync(
        string tenantId, string providerName, string providerRequestId, DateTimeOffset fetchedAt, CancellationToken cancellationToken = default)
        => CloseAsync(tenantId, providerName, providerRequestId, GenerationJobLedgerState.Fetched, fetchedAt, cancellationToken);

    /// <inheritdoc/>
    /// <remarks>Only a pending job changes; the encrypted provider data is unset with the state.</remarks>
    public async ValueTask<bool> CloseAsync(
        string tenantId, string providerName, string providerRequestId, GenerationJobLedgerState state, DateTimeOffset closedAt,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(state, GenerationJobLedgerState.Pending);
        var id = MongoGenerationJobDocument.KeyOf(tenantId, providerName, providerRequestId);
        var result = await _jobs.UpdateOneAsync(
            j => j.Id == id && j.State == GenerationJobLedgerState.Pending,
            Builders<MongoGenerationJobDocument>.Update
                .Set(j => j.State, state)
                .Set(j => j.FetchedAt, closedAt)
                .Unset(j => j.ProtectedProviderData)
                .Unset(j => j.ProviderDataIv),
            cancellationToken: cancellationToken);
        return result.MatchedCount > 0 || await _jobs.CountDocumentsAsync(j => j.Id == id, cancellationToken: cancellationToken) > 0;
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<GenerationJobRecord>> ListStalePendingAsync(
        DateTimeOffset submittedBefore, int limit, CancellationToken cancellationToken = default)
    {
        if (limit <= 0) return [];
        var documents = await _jobs
            .Find(j => j.State == GenerationJobLedgerState.Pending && j.SubmittedAt < submittedBefore)
            .SortBy(j => j.SubmittedAt)
            .Limit(limit)
            .ToListAsync(cancellationToken);
        return documents.Select(document => document.ToRecord()).ToArray();
    }

    /// <inheritdoc/>
    public async ValueTask<bool> ReplaceProviderDataAsync(
        string tenantId, string providerName, string providerRequestId, string expectedCipherText, string cipherText, string iv,
        CancellationToken cancellationToken = default)
    {
        var id = MongoGenerationJobDocument.KeyOf(tenantId, providerName, providerRequestId);
        var result = await _jobs.UpdateOneAsync(
            j => j.Id == id && j.State == GenerationJobLedgerState.Pending && j.ProtectedProviderData == expectedCipherText,
            Builders<MongoGenerationJobDocument>.Update.Set(j => j.ProtectedProviderData, cipherText).Set(j => j.ProviderDataIv, iv),
            cancellationToken: cancellationToken);
        return result.MatchedCount > 0;
    }

    /// <inheritdoc/>
    public async ValueTask<int> ClearExpiredProviderDataAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var result = await _jobs.UpdateManyAsync(
            j => j.ExpiresAt != null && j.ExpiresAt <= now && j.ProtectedProviderData != null,
            Builders<MongoGenerationJobDocument>.Update.Unset(j => j.ProtectedProviderData).Unset(j => j.ProviderDataIv),
            cancellationToken: cancellationToken);
        return (int)result.ModifiedCount;
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<GenerationJobRecord>> ListPendingAsync(
        string tenantId, DateTimeOffset submittedBefore, int limit, CancellationToken cancellationToken = default)
    {
        if (limit <= 0) return [];
        var documents = await _jobs
            .Find(j => j.TenantId == tenantId && j.State == GenerationJobLedgerState.Pending && j.SubmittedAt < submittedBefore)
            .SortBy(j => j.SubmittedAt)
            .Limit(limit)
            .ToListAsync(cancellationToken);
        return documents.Select(document => document.ToRecord()).ToArray();
    }
}

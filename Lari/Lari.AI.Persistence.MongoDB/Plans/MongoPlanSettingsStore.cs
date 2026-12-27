using System.Text.Json;
using Lari.AI.Core.Plans.Domain;
using Lari.AI.Core.Plans.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Plans;

/// <summary>Durable <see cref="IPlanSettingsStore"/> in the <c>plan_settings</c> collection; the tenant id is <c>_id</c>.</summary>
public sealed class MongoPlanSettingsStore : IPlanSettingsStore, IMongoCollectionMigration
{
    internal sealed class SettingsDocument
    {
        public string Id { get; set; } = string.Empty;
        public long Version { get; set; }
        public string Json { get; set; } = string.Empty;
    }

    private readonly IMongoCollection<SettingsDocument> _settings;

    /// <summary>Binds the store to the <c>plan_settings</c> collection of <paramref name="database"/>.</summary>
    public MongoPlanSettingsStore(IMongoDatabase database) => _settings = database.GetCollection<SettingsDocument>("plan_settings");

    /// <inheritdoc />
    /// <remarks>Only the <c>_id</c> index is needed.</remarks>
    public Task MigrateAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public async ValueTask<PlanSettings?> GetAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        var document = await _settings.Find(s => s.Id == tenantId).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return document is null ? null : JsonSerializer.Deserialize<PlanSettings>(document.Json);
    }

    /// <inheritdoc />
    public async ValueTask<PlanSettings?> TrySaveAsync(PlanSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var next = settings with { Version = settings.Version + 1 };
        var document = new SettingsDocument { Id = next.TenantId, Version = next.Version, Json = JsonSerializer.Serialize(next) };
        if (settings.Version == 0)
        {
            try
            {
                await _settings.InsertOneAsync(document, null, cancellationToken).ConfigureAwait(false);
                return next;
            }
            catch (MongoWriteException exception) when (exception.WriteError?.Category == ServerErrorCategory.DuplicateKey)
            {
                return null;
            }
        }

        var result = await _settings.ReplaceOneAsync(
            s => s.Id == next.TenantId && s.Version == settings.Version,
            document,
            new ReplaceOptions { IsUpsert = false },
            cancellationToken).ConfigureAwait(false);
        return result.MatchedCount == 1 ? next : null;
    }
}

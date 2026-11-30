using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Identity;

/// <summary>Finds memberships and settings written before access profiles (see <see cref="LegacyAccessDataFindings"/>), reading the raw documents.</summary>
internal sealed class MongoLegacyAccessDataProbe(IMongoDatabase database) : ILegacyAccessDataProbe
{
    public async ValueTask<LegacyAccessDataFindings> FindAsync(CancellationToken cancellationToken = default)
    {
        var memberships = 0;
        var candidates = await database.GetCollection<BsonDocument>("tenant_memberships")
            .Find(new BsonDocument("$and", new BsonArray
            {
                Missing("ProfileIds"),
                new BsonDocument("$or", new BsonArray
                {
                    new BsonDocument("Roles.0", new BsonDocument("$exists", true)),
                    new BsonDocument("Permissions.0", new BsonDocument("$exists", true))
                })
            }))
            .Project(new BsonDocument { { "Roles", 1 }, { "Permissions", 1 } })
            .Limit(10_000)
            .ToListAsync(cancellationToken);
        foreach (var document in candidates)
        {
            if (Texts(document, "Roles").Any()
                || Texts(document, "Permissions").Any(permission => !LariPermissions.HostLevel.Contains(permission, StringComparer.OrdinalIgnoreCase)))
            {
                memberships++;
            }
        }

        var settings = await database.GetCollection<BsonDocument>("system_settings")
            .CountDocumentsAsync(
                new BsonDocument("$and", new BsonArray
                {
                    Missing("DefaultProfileIds"),
                    new BsonDocument("$or", new BsonArray
                    {
                        new BsonDocument("DefaultRoles.0", new BsonDocument("$exists", true)),
                        new BsonDocument("DefaultPermissions.0", new BsonDocument("$exists", true))
                    })
                }),
                cancellationToken: cancellationToken);
        return new LegacyAccessDataFindings(memberships, (int)Math.Min(settings, int.MaxValue));
    }

    // Absent, null or an empty array.
    private static BsonDocument Missing(string field)
        => new("$or", new BsonArray
        {
            new BsonDocument(field, new BsonDocument("$exists", false)),
            new BsonDocument(field, BsonNull.Value),
            new BsonDocument(field, new BsonDocument("$size", 0))
        });

    private static IEnumerable<string> Texts(BsonDocument document, string name)
        => document.TryGetValue(name, out var value) && value is BsonArray array
            ? array.Where(item => item.IsString && !string.IsNullOrWhiteSpace(item.AsString)).Select(item => item.AsString)
            : [];
}

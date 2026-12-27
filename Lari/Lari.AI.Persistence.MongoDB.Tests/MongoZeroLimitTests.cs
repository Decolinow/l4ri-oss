using Lari.AI.Persistence.MongoDB.Billing;
using Lari.AI.Persistence.MongoDB.Identity;
using Lari.AI.Persistence.MongoDB.Runs;
using Lari.AI.Persistence.MongoDB.UserMedia;
using MongoDB.Driver;
using Xunit;

namespace Lari.AI.Persistence.MongoDB.Tests;

/// <summary>
/// The driver reads a limit of 0 as no limit. A store asked for nothing must answer nothing without asking the server, which is
/// why no server is needed here: a query that did go out would fail on the unreachable address.
/// </summary>
public sealed class MongoZeroLimitTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static IMongoDatabase Unreachable()
    {
        var settings = MongoClientSettings.FromConnectionString("mongodb://127.0.0.1:1");
        settings.ServerSelectionTimeout = TimeSpan.FromMilliseconds(200);
        return new MongoClient(settings).GetDatabase("zero_limit");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task NoLimitOfZeroOrLess_ReachesTheServer(int limit)
    {
        var database = Unreachable();
        var embeddings = new MongoEmbeddingUsageStore(database);
        var media = new MongoUserMediaRecordStore(database);

        Assert.Empty(await new MongoTenantMembershipStore(database).ListByProfileAsync("t", "p", limit, cancellationToken: Ct));
        Assert.Empty(await embeddings.ListAsync("t", limit: limit, cancellationToken: Ct));
        Assert.Empty(await embeddings.ListByBrandAsync("t", "b", limit: limit, cancellationToken: Ct));
        Assert.Empty(await new MongoGenerationUsageStore(database).ListAsync("t", limit: limit, cancellationToken: Ct));
        // Nothing to delete is nothing to send either.
        Assert.Equal(0, await embeddings.DeleteByIdsAsync("t", [], Ct));
        Assert.Equal(0, await new MongoGenerationUsageStore(database).DeleteByIdsAsync("t", [], Ct));
        Assert.Empty(await new MongoAgentRunEventStore(database).GetBySessionAsync("s", limit, Ct));
        Assert.Empty(await media.ListDueAsync(DateTimeOffset.UtcNow, limit, cancellationToken: Ct));
        Assert.Empty(await media.ListTombstonesAsync(DateTimeOffset.UtcNow, limit, Ct));
    }
}

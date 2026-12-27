using Lari.AI.ContractTests;
using Lari.AI.Core.ChannelApprovals;
using Lari.AI.Persistence.MongoDB.ChannelApprovals;
using MongoDB.Driver;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="ChannelApprovalStoreContractTests"/> suite against a real MongoDB instance (Docker-backed).</summary>
public sealed class MongoChannelApprovalStoreContractTests : ChannelApprovalStoreContractTests
{
    private IMongoDatabase? _database;

    protected override async Task<(IChannelApprovalPromptStore Prompts, IChannelSenderLinkStore Links)?> CreateStoresAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_channel_approvals_contract"));
        if (_database is null)
        {
            return null;
        }

        var prompts = new MongoChannelApprovalPromptStore(_database);
        var links = new MongoChannelSenderLinkStore(_database);
        if (!await IntegrationInfrastructure.TryRunMongoMigrationAsync(async () =>
            {
                await prompts.MigrateAsync(CancellationToken.None);
                await links.MigrateAsync(CancellationToken.None);
            }))
        {
            _database = null;
            return null;
        }

        return (prompts, links);
    }

    protected override async ValueTask DisposeStoresAsync()
    {
        if (_database is not null)
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(_database);
        }
    }
}

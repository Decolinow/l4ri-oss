using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Persistence.PostgreSql.DependencyInjection;
using Lari.AI.Persistence.PostgreSql.Memory;
using Lari.AI.Persistence.PostgreSql.Retrieval;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// Service-collection checks for the PostgreSQL policy-store registrations and
/// a serializer round-trip of the three stored records. No database is
/// contacted: the data source connects lazily and is never used.
/// </summary>
public sealed class PostgresPolicyStoresRegistrationTests
{
    [Fact]
    public void DurableStores_WinOverTheInMemoryDefaults_InEitherCallOrder()
    {
        foreach (var durableFirst in new[] { true, false })
        {
            var services = new ServiceCollection();
            services.AddSingleton(NpgsqlDataSource.Create(
                "Host=127.0.0.1;Port=1;Username=u;Password=p;Database=registration_only"));
            if (durableFirst)
            {
                services.AddLariPostgresMemoryPolicyStores();
                services.AddLariPostgresRagPolicyStore();
                services.AddLariInMemoryMemoryDefaults();
            }
            else
            {
                services.AddLariInMemoryMemoryDefaults();
                services.AddLariPostgresMemoryPolicyStores();
                services.AddLariPostgresRagPolicyStore();
            }

            using var provider = services.BuildServiceProvider();

            Assert.IsType<PostgresMemoryPolicyTemplateStore>(
                provider.GetRequiredService<IMemoryPolicyTemplateStore>());
            Assert.IsType<PostgresMemoryRankingPolicyStore>(
                provider.GetRequiredService<IMemoryRankingPolicyStore>());
            Assert.IsType<PostgresRagPolicyStore>(provider.GetRequiredService<IRagPolicyStore>());
        }
    }

    [Fact]
    public void TheCatalogRegistration_BringsTheDurableSourceSettings_InEitherCallOrder()
    {
        foreach (var durableFirst in new[] { true, false })
        {
            var services = new ServiceCollection();
            services.AddSingleton(NpgsqlDataSource.Create(
                "Host=127.0.0.1;Port=1;Username=u;Password=p;Database=registration_only"));
            if (durableFirst)
            {
                services.AddLariPostgresRagCatalogStore();
                services.AddLariInMemoryMemoryDefaults();
            }
            else
            {
                services.AddLariInMemoryMemoryDefaults();
                services.AddLariPostgresRagCatalogStore();
            }

            using var provider = services.BuildServiceProvider();

            Assert.IsType<PostgresRagSourceSettingsStore>(provider.GetRequiredService<IRagSourceSettingsStore>());
        }
    }

    [Fact]
    public void StoredRecords_RoundTripThroughTheStoreSerializer()
    {
        // Same options as PostgresStoreBase.JsonOptions (protected), mirrored here to
        // verify the positional record, required members and dictionary shapes.
        var options = new JsonSerializerOptions(JsonSerializerDefaults.General)
        {
            AllowOutOfOrderMetadataProperties = true
        };
        var ranking = MemoryRankingPolicy.CreateDefault("t") with
        {
            AgentId = new AgentId(Guid.NewGuid()),
            TierWeights = new Dictionary<string, double> { ["Vector"] = 0.7 }
        };
        var template = MemoryPolicy.CreateDefault("t", "n") with
        {
            Config = MemoryConfig.CreateDefault() with { ActiveTiers = [MemoryTierKind.Graph] }
        };
        var rag = RagPolicy.CreateDefault("t", "n") with
        {
            Chunking = new ChunkingOptions { MaxTokensPerChunk = 321 }
        };

        var rankingBack = JsonSerializer.Deserialize<MemoryRankingPolicy>(
            JsonSerializer.Serialize(ranking, options), options)!;
        var templateBack = JsonSerializer.Deserialize<MemoryPolicy>(
            JsonSerializer.Serialize(template, options), options)!;
        var ragBack = JsonSerializer.Deserialize<RagPolicy>(
            JsonSerializer.Serialize(rag, options), options)!;

        Assert.Equal(ranking.AgentId, rankingBack.AgentId);
        Assert.Equal(0.7, rankingBack.TierWeights!["Vector"]);
        Assert.Equal([MemoryTierKind.Graph], templateBack.Config.ActiveTiers);
        Assert.Equal(template.Id, templateBack.Id);
        Assert.Equal(321, ragBack.Chunking!.MaxTokensPerChunk);
        Assert.Equal(rag.HybridSearch, ragBack.HybridSearch);
    }
}

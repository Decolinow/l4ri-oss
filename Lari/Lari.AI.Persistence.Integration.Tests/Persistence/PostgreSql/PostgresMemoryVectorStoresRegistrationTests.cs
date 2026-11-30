using System.Text.Json;
using Lari.AI.Core.Memory.Vector;
using Lari.AI.Persistence.PostgreSql.DependencyInjection;
using Lari.AI.Persistence.PostgreSql.Memory;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// Service-collection checks for the vector job and embedding state stores that <c>AddLariPostgresMemoryGovernanceStores()</c>
/// registers, and a serializer round-trip of the stored records. No database is contacted: the data source connects lazily and is
/// never used.
/// </summary>
public sealed class PostgresMemoryVectorStoresRegistrationTests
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
                services.AddLariPostgresMemoryGovernanceStores();
                services.AddLariMemoryRuntimeServices();
            }
            else
            {
                services.AddLariMemoryRuntimeServices();
                services.AddLariPostgresMemoryGovernanceStores();
            }

            using var provider = services.BuildServiceProvider();

            Assert.IsType<PostgresMemoryVectorJobStore>(provider.GetRequiredService<IMemoryVectorJobStore>());
            Assert.Same(provider.GetRequiredService<IMemoryVectorJobStore>(), provider.GetRequiredService<IMemoryVectorJobQueue>());
            Assert.IsType<PostgresMemoryEmbeddingStateStore>(provider.GetRequiredService<IMemoryEmbeddingStateStore>());
        }
    }

    [Fact]
    public void StoredRecords_RoundTripThroughTheStoreSerializer()
    {
        // Same options as PostgresStoreBase.JsonOptions (protected), mirrored here to verify the positional records and init members.
        var options = new JsonSerializerOptions(JsonSerializerDefaults.General) { AllowOutOfOrderMetadataProperties = true };
        var now = new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);
        var job = new MemoryVectorJob("a", "t", "u", "m", 2, MemoryVectorJobKind.Reindex, MemoryVectorJobState.Failed, 3, now, now, now)
        {
            LeaseUntil = now.AddMinutes(1),
            ErrorCode = "provider_error",
            Reason = "reindex",
            RunId = "run"
        };
        var state = new MemoryEmbeddingState(
            "t",
            new MemoryEmbeddingProfile("openai", "m", 1536, 2),
            new MemoryReindexRun("r", MemoryReindexMode.Backfill, new MemoryEmbeddingProfile(null, null, 8, 3), MemoryReindexState.Running, now, now, "me")
            {
                Enqueued = 7,
                Cursor = "c",
                LeaseUntil = now,
                ErrorCode = "e"
            },
            now);

        var jobBack = JsonSerializer.Deserialize<MemoryVectorJob>(JsonSerializer.Serialize(job, options), options)!;
        var stateBack = JsonSerializer.Deserialize<MemoryEmbeddingState>(JsonSerializer.Serialize(state, options), options)!;

        Assert.Equal(job, jobBack);
        Assert.Equal(state.Active, stateBack.Active);
        Assert.Equal(state.Run, stateBack.Run);
        Assert.Equal(state.UpdatedAt, stateBack.UpdatedAt);
    }
}

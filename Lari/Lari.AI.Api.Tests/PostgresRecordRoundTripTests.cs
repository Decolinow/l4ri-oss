using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Documents.Domain;
using Lari.AI.Core.Integrations.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Tools.Domain;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>
/// The PostgreSQL stores keep each record as JSONB written and read with <c>System.Text.Json</c> (the options of
/// <c>PostgresStoreBase</c>: general defaults, out-of-order metadata allowed), where the MongoDB stores use BSON. These tests
/// need no database: they pin that the records of the RAG catalog, the integration catalog and memory governance survive that
/// serializer, including the members whose shape differs from BSON (an <c>object</c> default value, read-only collections,
/// an id record, a time span).
/// </summary>
public sealed class PostgresRecordRoundTripTests
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.General)
    {
        AllowOutOfOrderMetadataProperties = true
    };

    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static T RoundTrip<T>(T value)
        => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, Options), Options)!;

    [Fact]
    public void RagDocument_KeepsPagesChunkingOptionsAndIngestionState()
    {
        var document = new RagDocumentRecord(
            Guid.NewGuid(), "tenant-a", Guid.NewGuid(), "Policy", "Refunds", ["legal", "refunds"], 4, "policy.md",
            "text/markdown", "# Policy", RagDocumentStatus.Processing, ["doc-0", "doc-1"], "boom", T0, T0.AddMinutes(2))
        {
            ContentHash = "abc",
            RequestedByUserId = "user-1",
            Warning = "graph_incomplete",
            GraphRebuildUntil = T0.AddMinutes(7),
            FileSizeBytes = 1234,
            LineCount = 56,
            ClaimedBy = "worker-1",
            ClaimExpiresAt = T0.AddMinutes(5),
            Attempt = 3,
            NextAttemptAt = T0.AddMinutes(10),
            ChunksTotal = 40,
            ChunksDone = 12,
            IndexingOptions = new ChunkingOptions { Strategy = ChunkingStrategyKind.SemanticSimilarity, MaxTokensPerChunk = 256 },
            PageSpans = [new SourceSpan(1, 0, 100), new SourceSpan(null, 100, 200)],
        };

        var loaded = RoundTrip(document);

        Assert.Equal(document.Id, loaded.Id);
        Assert.Equal(RagDocumentStatus.Processing, loaded.Status);
        Assert.Equal(["legal", "refunds"], loaded.Tags);
        Assert.Equal(["doc-0", "doc-1"], loaded.ChunkIds);
        Assert.Equal(T0.AddMinutes(5), loaded.ClaimExpiresAt);
        Assert.Equal(document.IndexingOptions, loaded.IndexingOptions);
        Assert.Equal(document.PageSpans, loaded.PageSpans);
        Assert.Equal("graph_incomplete", loaded.Warning);
        Assert.Equal(T0.AddMinutes(7), loaded.GraphRebuildUntil);
        Assert.Equal(12, loaded.ChunksDone);
    }

    [Fact]
    public void RagCollection_KeepsTheHybridConfig()
    {
        var collection = new RagCollectionRecord
        {
            Id = Guid.NewGuid(),
            TenantId = "tenant-a",
            Name = "Handbook",
            VectorStoreName = "qdrant-main",
            EmbeddingDimensions = 768,
            IsEnabled = false,
            HybridConfig = new HybridSearchConfig { GraphEnabled = true, FusionType = FusionStrategyKind.WeightedLinear, MaxResults = 9 },
            QueryLogEnabled = false,
            EmbeddingModuleName = "openrouter",
        };

        var loaded = RoundTrip(collection);

        Assert.Equal(collection, loaded);
    }

    [Fact]
    public void RagCleanupTask_KeepsItsDocumentChunks()
    {
        var task = new RagCleanupTask
        {
            Id = Guid.NewGuid(),
            TenantId = "tenant-a",
            Kind = RagCleanupTaskKind.CollectionDelete,
            CollectionId = Guid.NewGuid(),
            VectorStoreName = "qdrant-main",
            DocumentChunks = [new RagCleanupDocument(Guid.NewGuid(), ["c1", "c2"])],
            Attempts = 2,
            LastError = "boom",
            CreatedAt = T0,
            UpdatedAt = T0.AddMinutes(1),
        };

        var loaded = RoundTrip(task);

        Assert.Equal(RagCleanupTaskKind.CollectionDelete, loaded.Kind);
        Assert.Equal(["c1", "c2"], Assert.Single(loaded.DocumentChunks).ChunkIds);
        Assert.Equal(2, loaded.Attempts);
        Assert.Equal(T0, loaded.CreatedAt);
    }

    [Fact]
    public void ApiTool_KeepsAuthenticationParametersAndExecutionMode()
    {
        var tool = new ApiToolRecord(
            Guid.NewGuid(), "tenant-a", "Weather", "weather", "Reads", "POST", "https://api.example.test/{city}", "{}",
            "application/json", new Dictionary<string, string> { ["X-Trace"] = "1" },
            [new ApiToolParameter("city", "The city", "string", true, "Lisbon")], false, ToolRisk.Write, true, ["admin"],
            ["weather.read"], 12, T0, T0.AddMinutes(1))
        {
            Authentication = new ApiToolAuthentication(ApiToolAuthenticationType.ApiKey, "key", "X-Api-Key"),
            Annotation = "Looking up ${city}",
            ExecutionMode = ToolExecutionMode.Background,
            CredentialMigrationFailed = true,
        };

        var loaded = RoundTrip(tool);

        Assert.Equal("1", loaded.Headers["X-Trace"]);
        Assert.Equal(new ApiToolParameter("city", "The city", "string", true, "Lisbon"), Assert.Single(loaded.Parameters));
        Assert.Equal(tool.Authentication, loaded.Authentication);
        Assert.Equal(ToolRisk.Write, loaded.Risk);
        Assert.Equal(ToolExecutionMode.Background, loaded.ExecutionMode);
        Assert.True(loaded.CredentialMigrationFailed);
    }

    [Fact]
    public void McpServer_KeepsTransportEnvironmentAndTools()
    {
        var tool = new ManagedMcpTool(
            "read", "files_read", "Reads a file", "{}",
            [new ToolParameterDescriptor("path", "The path", "string", true, "readme.md")],
            true, ToolRisk.ReadOnly, false, [], [])
        {
            Annotation = "Reading ${path}",
            ExecutionMode = ToolExecutionMode.Background,
        };
        var server = new McpServerRecord(
            Guid.NewGuid(), "tenant-a", "Files", "npx", "-y files", "/srv", true, [tool], "Ready", null, T0, T0, T0)
        {
            Url = "https://mcp.example.test/sse",
            Authentication = new ApiToolAuthentication(ApiToolAuthenticationType.Bearer, "token"),
            Transport = McpTransports.Sse,
            EnvironmentVariables = new Dictionary<string, string> { ["LEVEL"] = "debug" },
            SecretEnvironmentVariables = new Dictionary<string, string> { ["TOKEN"] = "token" },
            CredentialMigrationFailed = true,
        };

        var loaded = RoundTrip(server);

        Assert.Equal(McpTransports.Sse, loaded.Transport);
        Assert.Equal("debug", loaded.EnvironmentVariables["LEVEL"]);
        Assert.Equal("token", loaded.SecretEnvironmentVariables["TOKEN"]);
        Assert.Equal(server.Authentication, loaded.Authentication);
        Assert.True(loaded.CredentialMigrationFailed);
        var loadedTool = Assert.Single(loaded.Tools);
        Assert.Equal("files_read", loadedTool.ExposedName);
        Assert.Equal(ToolExecutionMode.Background, loadedTool.ExecutionMode);
        // The default value is an object, so it comes back as a JsonElement: the text is what survives.
        var parameter = Assert.Single(loadedTool.Parameters);
        Assert.Equal("readme.md", parameter.DefaultValue?.ToString());
    }

    [Fact]
    public void McpServer_WithoutTheOptionalMembersReadsWithDefaults()
    {
        var server = new McpServerRecord(
            Guid.NewGuid(), "tenant-a", "Files", "npx", string.Empty, null, true, [], "Ready", null, null, T0, T0);

        var loaded = RoundTrip(server);

        Assert.Equal(McpTransports.Stdio, loaded.Transport);
        Assert.Empty(loaded.EnvironmentVariables);
        Assert.Empty(loaded.SecretEnvironmentVariables);
        Assert.Null(loaded.Url);
        Assert.Null(loaded.LastDiscoveredAt);
    }

    [Fact]
    public void MemoryGovernancePolicy_KeepsAgentIdAndRetention()
    {
        var policy = new MemoryGovernancePolicy(
            "tenant-a", AgentId.Create(), false, TimeSpan.FromDays(30) + TimeSpan.FromSeconds(5), T0, "admin-1");

        var loaded = RoundTrip(policy);

        Assert.Equal(policy.AgentId, loaded.AgentId);
        Assert.Equal(policy.RetentionPeriod, loaded.RetentionPeriod);
        Assert.False(loaded.IsEnabled);
        Assert.Equal(T0, loaded.UpdatedAt);

        var tenantWide = RoundTrip(policy with { AgentId = null, RetentionPeriod = null });
        Assert.Null(tenantWide.AgentId);
        Assert.Null(tenantWide.RetentionPeriod);
    }

    [Fact]
    public void MemoryAuditEntry_KeepsTheAgentAndTheSearchScores()
    {
        var entry = new MemoryAuditEntry(Guid.NewGuid(), "tenant-a", "user-1", MemoryAuditAction.Search, "query excerpt", T0)
        {
            MemoryId = "m-1",
            SessionId = "s-1",
            RunId = "r-1",
            AgentId = AgentId.Create(),
            DeletedAt = T0.AddMinutes(1),
            ResolvedStrategy = "ReciprocalRankFusion",
            PerBackendScores = new Dictionary<string, double> { ["fulltext"] = 0.5, ["vector"] = 0.75 },
            FusedScore = 0.6,
            FinalScore = 0.9,
            ReturnedCount = 3,
            Category = "preference",
            Tiers = [MemoryTierKind.FullText, MemoryTierKind.Vector],
        };

        var loaded = RoundTrip(entry);

        Assert.Equal(MemoryAuditAction.Search, loaded.Action);
        Assert.Equal(entry.AgentId, loaded.AgentId);
        Assert.Equal(0.75, loaded.PerBackendScores!["vector"]);
        Assert.Equal(0.6, loaded.FusedScore);
        Assert.Equal(0.9, loaded.FinalScore);
        Assert.Equal(3, loaded.ReturnedCount);
        Assert.Equal(T0.AddMinutes(1), loaded.DeletedAt);
        Assert.Equal("query excerpt", loaded.Detail);
        Assert.Equal("preference", loaded.Category);
        Assert.Equal([MemoryTierKind.FullText, MemoryTierKind.Vector], loaded.Tiers);
    }
}

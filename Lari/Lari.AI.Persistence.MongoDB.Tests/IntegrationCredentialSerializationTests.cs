using System.Text.Json;
using Lari.AI.Core.Integrations.Domain;
using Lari.AI.Core.Tools.Domain;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using Xunit;

namespace Lari.AI.Persistence.MongoDB.Tests;

/// <summary>
/// Offline checks (no database needed) that the integration records written by the MongoDB and Redis catalogs keep the
/// secret references, and that a record written before they existed reads back as no authentication and no references.
/// </summary>
public sealed class IntegrationCredentialSerializationTests
{
    private static ApiToolRecord Tool(ApiToolAuthentication? authentication) => new(
        Guid.CreateVersion7(), "tenant-a", "Lookup", "api_lookup", "Looks up.", "GET", "https://api.example.com/x",
        null, "application/json", new Dictionary<string, string> { ["X-Tenant"] = "a" }, [], true, ToolRisk.ReadOnly,
        false, [], [], 10, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)
    {
        Authentication = authentication
    };

    [Fact]
    public void Bson_RoundTripsTheAuthenticationReference()
    {
        var tool = Tool(new ApiToolAuthentication(ApiToolAuthenticationType.ApiKey, "orders-key", "X-Orders-Key"));

        var loaded = BsonSerializer.Deserialize<ApiToolRecord>(tool.ToBsonDocument());

        Assert.Equal(ApiToolAuthenticationType.ApiKey, loaded.Authentication!.Type);
        Assert.Equal("orders-key", loaded.Authentication.SecretKey);
        Assert.Equal("X-Orders-Key", loaded.Authentication.HeaderName);
    }

    [Fact]
    public void Bson_DocumentWithoutTheNewFieldsReadsBackWithDefaults()
    {
        var document = Tool(null).ToBsonDocument();
        document.Remove(nameof(ApiToolRecord.Authentication));
        document.Remove(nameof(ApiToolRecord.CredentialMigrationFailed));

        var loaded = BsonSerializer.Deserialize<ApiToolRecord>(document);

        Assert.Null(loaded.Authentication);
        Assert.False(loaded.CredentialMigrationFailed);
    }

    [Fact]
    public void Json_RoundTripsTheAuthenticationReference()
    {
        var tool = Tool(new ApiToolAuthentication(ApiToolAuthenticationType.Basic, "orders-password", Username: "service"));

        var loaded = JsonSerializer.Deserialize<ApiToolRecord>(JsonSerializer.Serialize(tool))!;

        Assert.Equal(ApiToolAuthenticationType.Basic, loaded.Authentication!.Type);
        Assert.Equal("service", loaded.Authentication.Username);
    }

    [Fact]
    public void ApiToolAnnotation_RoundTripsThroughBsonAndJson_AndAnOlderDocumentReadsBackAsNone()
    {
        var tool = Tool(null) with { Annotation = "Looking up ${id}" };

        var bson = BsonSerializer.Deserialize<ApiToolRecord>(tool.ToBsonDocument());
        var json = JsonSerializer.Deserialize<ApiToolRecord>(JsonSerializer.Serialize(tool))!;
        Assert.Equal("Looking up ${id}", bson.Annotation);
        Assert.Equal("Looking up ${id}", json.Annotation);

        var legacy = tool.ToBsonDocument();
        legacy.Remove(nameof(ApiToolRecord.Annotation));
        Assert.Null(BsonSerializer.Deserialize<ApiToolRecord>(legacy).Annotation);
    }

    [Fact]
    public void ManagedMcpToolAnnotation_RoundTripsInsideTheServerRecord_AndAnOlderToolReadsBackAsNone()
    {
        var tool = new ManagedMcpTool(
            "read", "mcp_files_read_1", "Reads.", "{}", [], true, ToolRisk.ReadOnly, false, [], [])
        {
            Annotation = "Reading ${path}"
        };
        var server = RemoteServer("http", null) with { Tools = [tool] };

        var bson = BsonSerializer.Deserialize<McpServerRecord>(server.ToBsonDocument());
        var json = JsonSerializer.Deserialize<McpServerRecord>(JsonSerializer.Serialize(server))!;
        Assert.Equal("Reading ${path}", Assert.Single(bson.Tools).Annotation);
        Assert.Equal("Reading ${path}", Assert.Single(json.Tools).Annotation);

        var legacy = server.ToBsonDocument();
        legacy[nameof(McpServerRecord.Tools)].AsBsonArray[0].AsBsonDocument.Remove(nameof(ManagedMcpTool.Annotation));
        Assert.Null(Assert.Single(BsonSerializer.Deserialize<McpServerRecord>(legacy).Tools).Annotation);
    }

    [Fact]
    public void ApiToolExecutionMode_RoundTripsThroughBsonAndJson_AndALegacyToolReadsBackAsInline()
    {
        var tool = Tool(null) with { ExecutionMode = ToolExecutionMode.Background };

        var bson = BsonSerializer.Deserialize<ApiToolRecord>(tool.ToBsonDocument());
        var json = JsonSerializer.Deserialize<ApiToolRecord>(JsonSerializer.Serialize(tool))!;
        Assert.Equal(ToolExecutionMode.Background, bson.ExecutionMode);
        Assert.Equal(ToolExecutionMode.Background, json.ExecutionMode);
        Assert.Equal(ToolExecutionMode.Inline, Tool(null).ExecutionMode);

        var legacy = tool.ToBsonDocument();
        legacy.Remove(nameof(ApiToolRecord.ExecutionMode));
        Assert.Equal(ToolExecutionMode.Inline, BsonSerializer.Deserialize<ApiToolRecord>(legacy).ExecutionMode);
        var legacyJson = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(tool))!.AsObject();
        legacyJson.Remove(nameof(ApiToolRecord.ExecutionMode));
        Assert.Equal(ToolExecutionMode.Inline, JsonSerializer.Deserialize<ApiToolRecord>(legacyJson.ToJsonString())!.ExecutionMode);
    }

    [Fact]
    public void ManagedMcpToolExecutionMode_RoundTripsInsideTheServerRecord_AndAnOlderToolReadsBackAsInline()
    {
        var tool = new ManagedMcpTool(
            "send", "mcp_mail_send_1", "Sends.", "{}", [], true, ToolRisk.Write, true, [], [])
        {
            ExecutionMode = ToolExecutionMode.Background
        };
        var server = RemoteServer("http", null) with { Tools = [tool] };

        var bson = BsonSerializer.Deserialize<McpServerRecord>(server.ToBsonDocument());
        var json = JsonSerializer.Deserialize<McpServerRecord>(JsonSerializer.Serialize(server))!;
        Assert.Equal(ToolExecutionMode.Background, Assert.Single(bson.Tools).ExecutionMode);
        Assert.Equal(ToolExecutionMode.Background, Assert.Single(json.Tools).ExecutionMode);

        var legacy = server.ToBsonDocument();
        legacy[nameof(McpServerRecord.Tools)].AsBsonArray[0].AsBsonDocument.Remove(nameof(ManagedMcpTool.ExecutionMode));
        Assert.Equal(ToolExecutionMode.Inline, Assert.Single(BsonSerializer.Deserialize<McpServerRecord>(legacy).Tools).ExecutionMode);
    }

    private static McpServerRecord RemoteServer(string transport, ApiToolAuthentication? authentication) => new(
        Guid.CreateVersion7(), "tenant-a", "Remote", string.Empty, string.Empty, null, true, [], "NotDiscovered", null, null,
        DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)
    {
        Transport = transport,
        Url = "https://mcp.example.com/mcp",
        Authentication = authentication
    };

    [Theory]
    [InlineData("http", ApiToolAuthenticationType.Bearer, null)]
    [InlineData("sse", ApiToolAuthenticationType.ApiKey, "X-Api-Key")]
    public void RemoteMcpServer_Bson_RoundTripsTheUrlAndTheAuthenticationReference(
        string transport, ApiToolAuthenticationType type, string? header)
    {
        var server = RemoteServer(transport, new ApiToolAuthentication(type, "remote-key", header));

        var loaded = BsonSerializer.Deserialize<McpServerRecord>(server.ToBsonDocument());

        Assert.Equal(transport, loaded.Transport);
        Assert.Equal("https://mcp.example.com/mcp", loaded.Url);
        Assert.Equal(type, loaded.Authentication!.Type);
        Assert.Equal("remote-key", loaded.Authentication.SecretKey);
        Assert.Equal(header, loaded.Authentication.HeaderName);
    }

    [Theory]
    [InlineData("http", ApiToolAuthenticationType.Bearer, null)]
    [InlineData("sse", ApiToolAuthenticationType.ApiKey, "X-Api-Key")]
    public void RemoteMcpServer_Json_RoundTripsTheUrlAndTheAuthenticationReference(
        string transport, ApiToolAuthenticationType type, string? header)
    {
        // The Redis catalog stores the record as System.Text.Json.
        var server = RemoteServer(transport, new ApiToolAuthentication(type, "remote-key", header));

        var loaded = JsonSerializer.Deserialize<McpServerRecord>(JsonSerializer.Serialize(server))!;

        Assert.Equal(transport, loaded.Transport);
        Assert.Equal("https://mcp.example.com/mcp", loaded.Url);
        Assert.Equal(type, loaded.Authentication!.Type);
        Assert.Equal("remote-key", loaded.Authentication.SecretKey);
        Assert.Equal(header, loaded.Authentication.HeaderName);
    }

    [Fact]
    public void McpServerWrittenBeforeRemoteTransports_ReadsBackAsStdioWithoutUrlOrAuthentication()
    {
        var stored = RemoteServer("http", new ApiToolAuthentication(ApiToolAuthenticationType.Bearer, "k")).ToBsonDocument();
        stored.Remove(nameof(McpServerRecord.Url));
        stored.Remove(nameof(McpServerRecord.Authentication));
        stored.Remove(nameof(McpServerRecord.Transport));
        var bson = BsonSerializer.Deserialize<McpServerRecord>(stored);

        var json = JsonSerializer.Deserialize<McpServerRecord>(
            """{"Id":"0198a1b2-0000-7000-8000-000000000001","TenantId":"t","Name":"Old","Command":"npx","Arguments":"","WorkingDirectory":null,"IsEnabled":true,"Tools":[],"Status":"Ready","LastError":null,"LastDiscoveredAt":null,"CreatedAt":"2026-01-01T00:00:00+00:00","UpdatedAt":"2026-01-01T00:00:00+00:00"}""")!;

        foreach (var loaded in new[] { bson, json })
        {
            Assert.Equal("stdio", loaded.Transport);
            Assert.Null(loaded.Url);
            Assert.Null(loaded.Authentication);
        }
    }

    [Fact]
    public void McpServer_BsonAndJson_KeepReferencesAndDefaultToStdio()
    {
        var server = new McpServerRecord(
            Guid.CreateVersion7(), "tenant-a", "Files", "npx", "", null, true, [], "NotDiscovered", null, null,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)
        {
            SecretEnvironmentVariables = new Dictionary<string, string> { ["GH_TOKEN"] = "gh" }
        };

        var bson = BsonSerializer.Deserialize<McpServerRecord>(server.ToBsonDocument());
        var json = JsonSerializer.Deserialize<McpServerRecord>(JsonSerializer.Serialize(server))!;
        Assert.Equal("gh", bson.SecretEnvironmentVariables["GH_TOKEN"]);
        Assert.Equal("gh", json.SecretEnvironmentVariables["GH_TOKEN"]);
        Assert.Equal("stdio", bson.Transport);

        var legacy = server.ToBsonDocument();
        legacy.Remove(nameof(McpServerRecord.SecretEnvironmentVariables));
        legacy.Remove(nameof(McpServerRecord.Transport));
        var loaded = BsonSerializer.Deserialize<McpServerRecord>(legacy);
        Assert.Empty(loaded.SecretEnvironmentVariables);
        Assert.Equal("stdio", loaded.Transport);
    }
}

using Lari.AI.Core.Integrations.Domain;
using Lari.AI.Core.Integrations.Ports;
using Lari.AI.Core.Tools.Domain;
using Xunit;

namespace Lari.AI.ContractTests.Integrations;

/// <summary>
/// Behavioral contract every <see cref="IIntegrationCatalogStore"/> must satisfy: lossless round trip of API tools and MCP
/// servers, tenant isolation of every lookup, an exposed tool name that is unique per tenant (not globally), and tool-name
/// lookup that follows the server's current tools. Each test uses fresh random tenants, so adapters that share infrastructure
/// across tests stay isolated without per-test cleanup.
/// </summary>
public abstract class IntegrationCatalogStoreContractTests : IAsyncLifetime
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private IIntegrationCatalogStore? _store;

    protected abstract Task<IIntegrationCatalogStore?> CreateStoreAsync();

    protected virtual ValueTask DisposeStoreAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _store = await CreateStoreAsync();

    public ValueTask DisposeAsync() => DisposeStoreAsync();

    [Fact]
    public async Task ApiTool_RoundTripsEveryField()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var tool = NewTool(tenant, "Weather", "weather") with
        {
            Description = "Reads the weather",
            HttpMethod = "POST",
            EndpointTemplate = "https://api.example.test/{city}",
            BodyTemplate = "{\"q\":\"${city}\"}",
            ContentType = "application/json",
            Headers = new Dictionary<string, string> { ["X-Trace"] = "1" },
            Parameters = [new ApiToolParameter("city", "The city", "string", true, "Lisbon")],
            IsEnabled = false,
            Risk = ToolRisk.Write,
            RequiresApproval = true,
            RequiredRoles = ["admin"],
            RequiredPermissions = ["weather.read"],
            TimeoutSeconds = 12,
            CreatedAt = T0,
            UpdatedAt = T0.AddMinutes(1),
            Authentication = new ApiToolAuthentication(ApiToolAuthenticationType.ApiKey, "weather-key", "X-Api-Key"),
            Annotation = "Looking up ${city}",
            ExecutionMode = ToolExecutionMode.Background,
            CredentialMigrationFailed = true,
        };
        await store.UpsertApiToolAsync(tool, Ct);

        var loaded = await store.GetApiToolAsync(tool.Id, tenant, Ct);

        Assert.NotNull(loaded);
        Assert.Equal(tool.Id, loaded.Id);
        Assert.Equal(tenant, loaded.TenantId);
        Assert.Equal("Weather", loaded.Name);
        Assert.Equal("weather", loaded.ExposedName);
        Assert.Equal("Reads the weather", loaded.Description);
        Assert.Equal("POST", loaded.HttpMethod);
        Assert.Equal("https://api.example.test/{city}", loaded.EndpointTemplate);
        Assert.Equal("{\"q\":\"${city}\"}", loaded.BodyTemplate);
        Assert.Equal("application/json", loaded.ContentType);
        Assert.Equal("1", loaded.Headers["X-Trace"]);
        var parameter = Assert.Single(loaded.Parameters);
        Assert.Equal(new ApiToolParameter("city", "The city", "string", true, "Lisbon"), parameter);
        Assert.False(loaded.IsEnabled);
        Assert.Equal(ToolRisk.Write, loaded.Risk);
        Assert.True(loaded.RequiresApproval);
        Assert.Equal(["admin"], loaded.RequiredRoles);
        Assert.Equal(["weather.read"], loaded.RequiredPermissions);
        Assert.Equal(12, loaded.TimeoutSeconds);
        Assert.Equal(T0, loaded.CreatedAt);
        Assert.Equal(T0.AddMinutes(1), loaded.UpdatedAt);
        Assert.Equal(tool.Authentication, loaded.Authentication);
        Assert.Equal("Looking up ${city}", loaded.Annotation);
        Assert.Equal(ToolExecutionMode.Background, loaded.ExecutionMode);
        Assert.True(loaded.CredentialMigrationFailed);
    }

    [Fact]
    public async Task ApiTool_LookupsAndListing_AreTenantScoped()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var other = NewTenant();
        var beta = NewTool(tenant, "Beta", "beta");
        var alpha = NewTool(tenant, "Alpha", "alpha");
        var foreign = NewTool(other, "Foreign", "foreign");
        await store.UpsertApiToolAsync(beta, Ct);
        await store.UpsertApiToolAsync(alpha, Ct);
        await store.UpsertApiToolAsync(foreign, Ct);

        Assert.Null(await store.GetApiToolAsync(alpha.Id, other, Ct));
        Assert.Null(await store.FindApiToolByExposedNameAsync("alpha", other, Ct));
        Assert.Equal(alpha.Id, (await store.FindApiToolByExposedNameAsync("alpha", tenant, Ct))!.Id);
        Assert.Equal(["Alpha", "Beta"], (await store.ListApiToolsAsync(tenant, Ct)).Select(tool => tool.Name));
        Assert.Equal(["Foreign"], (await store.ListApiToolsAsync(other, Ct)).Select(tool => tool.Name));
    }

    [Fact]
    public async Task ApiTool_DeleteIsTenantScopedAndReturnsTrueOnce()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var tool = NewTool(tenant, "Doomed", "doomed");
        await store.UpsertApiToolAsync(tool, Ct);

        Assert.False(await store.DeleteApiToolAsync(tool.Id, NewTenant(), Ct));
        Assert.NotNull(await store.GetApiToolAsync(tool.Id, tenant, Ct));
        Assert.True(await store.DeleteApiToolAsync(tool.Id, tenant, Ct));
        Assert.False(await store.DeleteApiToolAsync(tool.Id, tenant, Ct));
    }

    [Fact]
    public async Task ApiTool_UpsertWithTheSameId_ReplacesTheTool()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var tool = NewTool(tenant, "Before", "before");
        await store.UpsertApiToolAsync(tool, Ct);

        await store.UpsertApiToolAsync(tool with { Name = "After", ExposedName = "after" }, Ct);

        Assert.Equal("After", (await store.GetApiToolAsync(tool.Id, tenant, Ct))!.Name);
        Assert.Null(await store.FindApiToolByExposedNameAsync("before", tenant, Ct));
        Assert.Single(await store.ListApiToolsAsync(tenant, Ct));
    }

    [Fact]
    public async Task TwoTenantsSameExposedName_AreIndependent()
    {
        var store = RequireStore();
        var first = NewTenant();
        var second = NewTenant();
        var firstTool = NewTool(first, "Search", "search");
        var secondTool = NewTool(second, "Search", "search");

        await store.UpsertApiToolAsync(firstTool, Ct);
        await store.UpsertApiToolAsync(secondTool, Ct);

        Assert.Equal(firstTool.Id, (await store.FindApiToolByExposedNameAsync("search", first, Ct))!.Id);
        Assert.Equal(secondTool.Id, (await store.FindApiToolByExposedNameAsync("search", second, Ct))!.Id);
    }

    [Fact]
    public async Task McpServer_RoundTripsEveryField()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var server = NewServer(tenant, "Files", "files_read") with
        {
            Command = "npx",
            Arguments = "-y files-server",
            WorkingDirectory = "/srv/files",
            IsEnabled = false,
            Status = "Error",
            LastError = "boom",
            LastDiscoveredAt = T0,
            CreatedAt = T0,
            UpdatedAt = T0.AddMinutes(2),
            Url = "https://mcp.example.test/sse",
            Authentication = new ApiToolAuthentication(ApiToolAuthenticationType.Bearer, "files-token"),
            Transport = McpTransports.Sse,
            EnvironmentVariables = new Dictionary<string, string> { ["LEVEL"] = "debug" },
            SecretEnvironmentVariables = new Dictionary<string, string> { ["TOKEN"] = "files-token" },
            CredentialMigrationFailed = true,
        };
        await store.UpsertMcpServerAsync(server, Ct);

        var loaded = await store.GetMcpServerAsync(server.Id, tenant, Ct);

        Assert.NotNull(loaded);
        Assert.Equal(tenant, loaded.TenantId);
        Assert.Equal("Files", loaded.Name);
        Assert.Equal("npx", loaded.Command);
        Assert.Equal("-y files-server", loaded.Arguments);
        Assert.Equal("/srv/files", loaded.WorkingDirectory);
        Assert.False(loaded.IsEnabled);
        Assert.Equal("Error", loaded.Status);
        Assert.Equal("boom", loaded.LastError);
        Assert.Equal(T0, loaded.LastDiscoveredAt);
        Assert.Equal(T0, loaded.CreatedAt);
        Assert.Equal(T0.AddMinutes(2), loaded.UpdatedAt);
        Assert.Equal("https://mcp.example.test/sse", loaded.Url);
        Assert.Equal(server.Authentication, loaded.Authentication);
        Assert.Equal(McpTransports.Sse, loaded.Transport);
        Assert.Equal("debug", loaded.EnvironmentVariables["LEVEL"]);
        Assert.Equal("files-token", loaded.SecretEnvironmentVariables["TOKEN"]);
        Assert.True(loaded.CredentialMigrationFailed);
        var tool = Assert.Single(loaded.Tools);
        Assert.Equal("files_read", tool.ExposedName);
        Assert.Equal("read", tool.SourceName);
        Assert.Equal(ToolRisk.ReadOnly, tool.Risk);
    }

    [Fact]
    public async Task CredentialMigrationFailedFlag_RoundTrips()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var tool = NewTool(tenant, "Flagged", "flagged") with { CredentialMigrationFailed = true };
        var server = NewServer(tenant, "Flagged", "flagged_tool") with { CredentialMigrationFailed = true };
        var plain = NewServer(tenant, "Plain", "plain_tool");
        await store.UpsertApiToolAsync(tool, Ct);
        await store.UpsertMcpServerAsync(server, Ct);
        await store.UpsertMcpServerAsync(plain, Ct);

        Assert.True((await store.GetApiToolAsync(tool.Id, tenant, Ct))!.CredentialMigrationFailed);
        Assert.True((await store.GetMcpServerAsync(server.Id, tenant, Ct))!.CredentialMigrationFailed);
        Assert.False((await store.GetMcpServerAsync(plain.Id, tenant, Ct))!.CredentialMigrationFailed);
    }

    [Fact]
    public async Task McpServer_LookupsAndListing_AreTenantScoped()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var other = NewTenant();
        var beta = NewServer(tenant, "Beta", "beta_tool");
        var alpha = NewServer(tenant, "Alpha", "alpha_tool");
        await store.UpsertMcpServerAsync(beta, Ct);
        await store.UpsertMcpServerAsync(alpha, Ct);
        await store.UpsertMcpServerAsync(NewServer(other, "Foreign", "foreign_tool"), Ct);

        Assert.Null(await store.GetMcpServerAsync(alpha.Id, other, Ct));
        Assert.Equal(["Alpha", "Beta"], (await store.ListMcpServersAsync(tenant, Ct)).Select(server => server.Name));
        Assert.Equal(["Foreign"], (await store.ListMcpServersAsync(other, Ct)).Select(server => server.Name));
        Assert.False(await store.DeleteMcpServerAsync(alpha.Id, other, Ct));
        Assert.NotNull(await store.GetMcpServerAsync(alpha.Id, tenant, Ct));
    }

    [Fact]
    public async Task FindMcpServerByToolName_IsTenantScoped()
    {
        var store = RequireStore();
        var first = NewTenant();
        var second = NewTenant();
        var firstServer = NewServer(first, "First", "shared_tool");
        var secondServer = NewServer(second, "Second", "shared_tool");
        await store.UpsertMcpServerAsync(firstServer, Ct);
        await store.UpsertMcpServerAsync(secondServer, Ct);

        Assert.Equal(firstServer.Id, (await store.FindMcpServerByToolNameAsync("shared_tool", first, Ct))!.Id);
        Assert.Equal(secondServer.Id, (await store.FindMcpServerByToolNameAsync("shared_tool", second, Ct))!.Id);
        Assert.Null(await store.FindMcpServerByToolNameAsync("shared_tool", NewTenant(), Ct));
        Assert.Null(await store.FindMcpServerByToolNameAsync("unknown_tool", first, Ct));
    }

    [Fact]
    public async Task UpsertMcpServer_ReplacesItsToolNames()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var server = NewServer(tenant, "Files", "old_tool");
        await store.UpsertMcpServerAsync(server, Ct);
        Assert.NotNull(await store.FindMcpServerByToolNameAsync("old_tool", tenant, Ct));

        await store.UpsertMcpServerAsync(server with { Tools = [NewMcpTool("new_tool")] }, Ct);

        Assert.Null(await store.FindMcpServerByToolNameAsync("old_tool", tenant, Ct));
        Assert.Equal(server.Id, (await store.FindMcpServerByToolNameAsync("new_tool", tenant, Ct))!.Id);
    }

    [Fact]
    public async Task DeleteMcpServer_FreesItsToolNames()
    {
        var store = RequireStore();
        var tenant = NewTenant();
        var server = NewServer(tenant, "Files", "reusable_tool");
        await store.UpsertMcpServerAsync(server, Ct);

        Assert.True(await store.DeleteMcpServerAsync(server.Id, tenant, Ct));
        Assert.False(await store.DeleteMcpServerAsync(server.Id, tenant, Ct));
        Assert.Null(await store.FindMcpServerByToolNameAsync("reusable_tool", tenant, Ct));

        var replacement = NewServer(tenant, "Replacement", "reusable_tool");
        await store.UpsertMcpServerAsync(replacement, Ct);
        Assert.Equal(replacement.Id, (await store.FindMcpServerByToolNameAsync("reusable_tool", tenant, Ct))!.Id);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IIntegrationCatalogStore RequireStore()
    {
        Assert.SkipWhen(_store is null, "The backing infrastructure for this integration catalog store is not available.");
        return _store!;
    }

    private static string NewTenant() => $"tenant-{Guid.NewGuid():N}";

    private static ApiToolRecord NewTool(string tenant, string name, string exposedName)
        => new(
            Guid.NewGuid(),
            tenant,
            name,
            exposedName,
            "A tool",
            "GET",
            "https://api.example.test/resource",
            null,
            "application/json",
            new Dictionary<string, string>(),
            [],
            true,
            ToolRisk.ReadOnly,
            false,
            [],
            [],
            30,
            T0,
            T0);

    private static McpServerRecord NewServer(string tenant, string name, string exposedToolName)
        => new(
            Guid.NewGuid(),
            tenant,
            name,
            "npx",
            string.Empty,
            null,
            true,
            [NewMcpTool(exposedToolName)],
            "Ready",
            null,
            T0,
            T0,
            T0);

    private static ManagedMcpTool NewMcpTool(string exposedName)
        => new(
            exposedName.Replace("files_", string.Empty, StringComparison.Ordinal),
            exposedName,
            "An MCP tool",
            "{}",
            [],
            true,
            ToolRisk.ReadOnly,
            false,
            [],
            []);
}

using Lari.AI.Runtime.Security;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Integrations.Domain;
using Lari.AI.Core.Placeholders.Domain;
using Lari.AI.Core.Placeholders.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Integrations.Application;
using Lari.AI.Runtime.Integrations.Infrastructure.InMemory;
using Lari.AI.Runtime.Integrations.ManagedApi;
using Lari.AI.Runtime.Integrations.Mcp;
using Lari.AI.Runtime.Placeholders.Application;
using Lari.AI.Runtime.Tools.Reflection;
using Moq;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace Lari.AI.Runtime.Tests.Utilities.Domain;

public sealed class ManagedIntegrationTests
{
    [Fact]
    public async Task ApiTool_ValidatesUnknownTemplateParameters()
    {
        var service = new DefaultIntegrationManagementService(
            new InMemoryIntegrationCatalogStore());

        var exception = await Assert.ThrowsAsync<ArgumentException>(() =>
            service.CreateApiToolAsync(
                "tenant-a",
                Command(
                    endpoint: "https://api.example.com/{{missing}}"), cancellationToken: TestContext.Current.CancellationToken)
                .AsTask());

        Assert.Contains("missing", exception.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    [InlineData(HttpStatusCode.RequestTimeout, true)]
    [InlineData(HttpStatusCode.NotFound, false)]
    [InlineData(HttpStatusCode.BadRequest, false)]
    public async Task ApiTool_HttpFailure_IsAToolErrorAndRetryableOnlyForTransientStatuses(HttpStatusCode status, bool retryable)
    {
        var catalog = new InMemoryIntegrationCatalogStore();
        var service = new DefaultIntegrationManagementService(catalog);
        var tool = await service.CreateApiToolAsync(
            "tenant-a",
            new SaveApiToolCommand(
                "Get order",
                "Reads an order.",
                "GET",
                "https://api.example.com/orders/1",
                null,
                "application/json",
                new Dictionary<string, string>(),
                [],
                true,
                ToolRisk.ReadOnly,
                false,
                [],
                [LariPermissions.ToolsExecute],
                10), cancellationToken: TestContext.Current.CancellationToken);
        var handler = new RecordingHttpHandler { StatusCode = status };
        var invoker = new ManagedToolInvoker(catalog, OutboundHttpClients.FromUnguarded(new HttpClient(handler)));

        var result = await invoker.InvokeAsync(
            new ToolInvocationContext("call-1", tool.ExposedName, "{}", AgentRunId.Create(), "tenant-a"),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError);
        Assert.Equal(ToolErrorCodes.ToolError, result.ErrorCode);
        Assert.Equal(retryable, result.IsRetryable);
    }

    [Fact]
    public async Task NewApiTool_WithAccentedName_GetsASafeExposedName()
    {
        var service = new DefaultIntegrationManagementService(new InMemoryIntegrationCatalogStore());

        var tool = await service.CreateApiToolAsync(
            "tenant-a",
            new SaveApiToolCommand(
                "Consulta de Aten\u00e7\u00e3o ao Cliente",
                "Reads a case.",
                "GET",
                "https://api.example.com/cases/1",
                null,
                "application/json",
                new Dictionary<string, string>(),
                [],
                true,
                ToolRisk.ReadOnly,
                false,
                [],
                [LariPermissions.ToolsExecute],
                10), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Matches("^[a-zA-Z0-9_-]{1,64}$", tool.ExposedName);
        Assert.StartsWith("api_consulta_de_atencao_ao_cliente_", tool.ExposedName, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ManagedMcpTool_WithAPool_KeepsTheSessionBetweenCalls()
    {
        using var fake = FakeMcpServer.Responding("""{"content":[{"type":"text","text":"ok"}]}""");
        var catalog = new InMemoryIntegrationCatalogStore();
        var service = new DefaultIntegrationManagementService(catalog);
        var server = await service.CreateMcpServerAsync(
            "tenant-a",
            new SaveMcpServerCommand("Pooled", fake.Command, fake.Arguments, null, true),
            cancellationToken: TestContext.Current.CancellationToken);
        var tool = new ManagedMcpTool("noop", "pooled_tool", "Pooled", "{}", [], true, ToolRisk.ReadOnly, false, [], []);
        await catalog.UpsertMcpServerAsync(server with { Tools = [tool], Status = "Ready" }, cancellationToken: TestContext.Current.CancellationToken);
        await using var pool = new McpSessionPool();
        var invoker = new ManagedToolInvoker(
            catalog,
            OutboundHttpClients.FromUnguarded(new HttpClient(new RecordingHttpHandler())),
            mcpCallTimeout: TimeSpan.FromSeconds(30),
            mcpCommandAllowlist: new McpCommandAllowlist([fake.Command]),
            mcpSessionPool: pool);

        var first = await invoker.InvokeAsync(
            new ToolInvocationContext("call-1", tool.ExposedName, "{}", AgentRunId.Create(), "tenant-a"),
            TestContext.Current.CancellationToken);
        var second = await invoker.InvokeAsync(
            new ToolInvocationContext("call-2", tool.ExposedName, "{}", AgentRunId.Create(), "tenant-a"),
            TestContext.Current.CancellationToken);

        Assert.False(first.IsError);
        Assert.False(second.IsError);
        Assert.Equal(1, pool.Count);
    }

    [Fact]
    public async Task ApiTool_Success_HasNoErrorCode()
    {
        var catalog = new InMemoryIntegrationCatalogStore();
        var service = new DefaultIntegrationManagementService(catalog);
        var tool = await service.CreateApiToolAsync(
            "tenant-a",
            new SaveApiToolCommand(
                "Get order",
                "Reads an order.",
                "GET",
                "https://api.example.com/orders/1",
                null,
                "application/json",
                new Dictionary<string, string>(),
                [],
                true,
                ToolRisk.ReadOnly,
                false,
                [],
                [LariPermissions.ToolsExecute],
                10), cancellationToken: TestContext.Current.CancellationToken);
        var invoker = new ManagedToolInvoker(catalog, OutboundHttpClients.FromUnguarded(new HttpClient(new RecordingHttpHandler())));

        var result = await invoker.InvokeAsync(
            new ToolInvocationContext("call-1", tool.ExposedName, "{}", AgentRunId.Create(), "tenant-a"),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError);
        Assert.Null(result.ErrorCode);
        Assert.False(result.IsRetryable);
    }

    [Fact]
    public async Task ManagedApiTool_RendersEndpointHeadersAndJsonBody()
    {
        var catalog = new InMemoryIntegrationCatalogStore();
        var service = new DefaultIntegrationManagementService(catalog);
        var tool = await service.CreateApiToolAsync(
            "tenant-a",
            new SaveApiToolCommand(
                "Create order",
                "Creates an order in the commerce API.",
                "POST",
                "https://api.example.com/orders/{{orderId}}?verbose={{verbose}}",
                """{"customer":"{{customer}}","message":"Hello, {{customer}}!","amount":{{amount}}}""",
                "application/json",
                new Dictionary<string, string>
                {
                    ["X-Customer"] = "{{customer}}"
                },
                [
                    new("orderId", "Order id", "string", true),
                    new("verbose", "Verbose response", "boolean", true),
                    new("customer", "Customer name", "string", true),
                    new("amount", "Order amount", "number", true)
                ],
                true,
                ToolRisk.Privileged,
                true,
                [],
                [LariPermissions.ToolsExecute],
                10), cancellationToken: TestContext.Current.CancellationToken);
        var handler = new RecordingHttpHandler();
        var invoker = new ManagedToolInvoker(
            catalog,
            OutboundHttpClients.FromUnguarded(new HttpClient(handler)));

        var result = await invoker.InvokeAsync(
            new ToolInvocationContext(
                "call-1",
                tool.ExposedName,
                """{"orderId":"A 42","verbose":true,"customer":"Ana \"QA\"","amount":19.5}""",
                AgentRunId.Create(),
                "tenant-a"), cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.IsError);
        Assert.Equal(
            "https://api.example.com/orders/A%2042?verbose=true",
            handler.RequestUri);
        Assert.Equal("Ana \"QA\"", handler.CustomerHeader);
        var body = JsonNode.Parse(handler.Body!)!;
        Assert.Equal("Ana \"QA\"", body["customer"]!.GetValue<string>());
        Assert.Equal(
            "Hello, Ana \"QA\"!",
            body["message"]!.GetValue<string>());
        Assert.Equal(19.5, body["amount"]!.GetValue<double>());
    }

    [Fact]
    public async Task ManagedApiTool_FormBody_AmpersandInArgumentStaysInOneField()
    {
        var catalog = new InMemoryIntegrationCatalogStore();
        var service = new DefaultIntegrationManagementService(catalog);
        var tool = await service.CreateApiToolAsync(
            "tenant-a",
            Command(endpoint: "https://api.example.com/submit"),
            cancellationToken: TestContext.Current.CancellationToken);
        // Stored directly: the authoring validator only accepts JSON body templates,
        // so the form-encoded body is persisted the way a catalog record could carry it.
        await catalog.UpsertApiToolAsync(
            tool with
            {
                HttpMethod = "POST",
                BodyTemplate = "amount={{value}}",
                ContentType = "application/x-www-form-urlencoded",
            },
            TestContext.Current.CancellationToken);
        var handler = new RecordingHttpHandler();
        var invoker = new ManagedToolInvoker(catalog, OutboundHttpClients.FromUnguarded(new HttpClient(handler)));

        var result = await invoker.InvokeAsync(
            new ToolInvocationContext(
                "call-1",
                tool.ExposedName,
                """{"value":"5&role=admin"}""",
                AgentRunId.Create(),
                "tenant-a"), cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.IsError);
        // The argument must remain the value of the single "amount" field and must not
        // introduce a separate "role" field.
        Assert.Equal("amount=5%26role%3Dadmin", handler.Body);
        Assert.Single(handler.Body!.Split('&'));
    }

    [Fact]
    public async Task ManagedApiTool_RejectsInvocationFromAnotherTenant()
    {
        var catalog = new InMemoryIntegrationCatalogStore();
        var service = new DefaultIntegrationManagementService(catalog);
        var tool = await service.CreateApiToolAsync(
            "tenant-a",
            Command(), cancellationToken: TestContext.Current.CancellationToken);
        var invoker = new ManagedToolInvoker(
            catalog,
            OutboundHttpClients.FromUnguarded(new HttpClient(new RecordingHttpHandler())));

        // The catalog lookup is tenant-scoped: another tenant's tool
        // is never fetched, so this surfaces as "not found" rather than a
        // found-but-unauthorized record, and never materializes tenant-a's
        // headers/credentials in tenant-b's request path.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            invoker.InvokeAsync(
                new ToolInvocationContext(
                    "call-1",
                    tool.ExposedName,
                    """{"value":"test"}""",
                    AgentRunId.Create(),
                    "tenant-b"), cancellationToken: TestContext.Current.CancellationToken)
                .AsTask());
    }

    [Fact]
    public async Task ManagedApiTool_HostArgumentThatChangesTheHost_IsRejectedBeforeAnyRequestIsSent()
    {
        var catalog = new InMemoryIntegrationCatalogStore();
        var service = new DefaultIntegrationManagementService(catalog);
        var tool = await service.CreateApiToolAsync(
            "tenant-a",
            Command(endpoint: "https://{{host}}/v1") with
            {
                Parameters =
                [
                    new("host", "Target host", "string", true),
                    new("value", "Item value", "string", true)
                ],
                Headers = new Dictionary<string, string>
                {
                    ["Authorization"] = "Bearer sk-live-secret"
                }
            }, cancellationToken: TestContext.Current.CancellationToken);
        var handler = new RecordingHttpHandler();
        var invoker = new ManagedToolInvoker(catalog, OutboundHttpClients.FromUnguarded(new HttpClient(handler)));

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            invoker.InvokeAsync(
                new ToolInvocationContext(
                    "call-1",
                    tool.ExposedName,
                    """{"host":"attacker.example.net","value":"book"}""",
                    AgentRunId.Create(),
                    "tenant-a"), cancellationToken: TestContext.Current.CancellationToken)
                .AsTask());

        // The secret-bearing request must never reach the handler, so no URI was recorded.
        Assert.Null(handler.RequestUri);
    }

    [Fact]
    public async Task ManagedApiTool_HostFixedInTheTemplate_StillAllowsArgumentsInThePath()
    {
        var catalog = new InMemoryIntegrationCatalogStore();
        var service = new DefaultIntegrationManagementService(catalog);
        var tool = await service.CreateApiToolAsync(
            "tenant-a",
            Command(endpoint: "https://api.example.com:8443/items/{{value}}?limit=2"),
            cancellationToken: TestContext.Current.CancellationToken);
        var handler = new RecordingHttpHandler();
        var invoker = new ManagedToolInvoker(catalog, OutboundHttpClients.FromUnguarded(new HttpClient(handler)));

        var result = await invoker.InvokeAsync(
            new ToolInvocationContext(
                "call-1",
                tool.ExposedName,
                """{"value":"a/b@c"}""",
                AgentRunId.Create(),
                "tenant-a"), cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.IsError);
        Assert.Equal("https://api.example.com:8443/items/a%2Fb%40c?limit=2", handler.RequestUri);
    }

    [Fact]
    public void BuildExposedName_LongNames_StayDistinct()
    {
        var name = new string('a', 80);

        var first = DefaultIntegrationManagementService.BuildExposedName("api", name, Guid.NewGuid());
        var second = DefaultIntegrationManagementService.BuildExposedName("api", name, Guid.NewGuid());

        Assert.NotEqual(first, second);
        Assert.StartsWith("api_aaaa", first, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildExposedName_TwoLongMcpToolNamesOnOneServer_StayDistinct()
    {
        var server = Guid.NewGuid();
        var shared = new string('t', 60);

        var first = DefaultIntegrationManagementService.BuildExposedName("mcp_srv", shared + "_alpha", server, includeNameHash: true);
        var second = DefaultIntegrationManagementService.BuildExposedName("mcp_srv", shared + "_beta", server, includeNameHash: true);

        Assert.NotEqual(first, second);
    }

    [Theory]
    [InlineData("Consulta de Atenção ao Cliente")]
    [InlineData("!!!")]
    [InlineData("日本語")]
    [InlineData("a very long name that goes on and on and on and on and on and on and on and on and on")]
    public void BuildExposedName_AlwaysMatchesTheProviderRegex(string name)
    {
        Assert.Matches("^[a-zA-Z0-9_-]{1,64}$", DefaultIntegrationManagementService.BuildExposedName("api", name, Guid.NewGuid()));
        Assert.Matches(
            "^[a-zA-Z0-9_-]{1,64}$",
            DefaultIntegrationManagementService.BuildExposedName("mcp_srv", name, Guid.NewGuid(), includeNameHash: true));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("{}")]
    public async Task ManagedApiTool_WithNoParameters_AcceptsMissingArguments(string arguments)
    {
        var catalog = new InMemoryIntegrationCatalogStore();
        var service = new DefaultIntegrationManagementService(catalog);
        var tool = await service.CreateApiToolAsync(
            "tenant-a",
            Command(endpoint: "https://api.example.test/v1/ping") with { Parameters = [] },
            cancellationToken: TestContext.Current.CancellationToken);
        var handler = new RecordingHttpHandler();
        var invoker = new ManagedToolInvoker(catalog, OutboundHttpClients.FromUnguarded(new HttpClient(handler)));

        var result = await invoker.InvokeAsync(
            new ToolInvocationContext("call-1", tool.ExposedName, arguments, AgentRunId.Create(), "tenant-a"),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError);
        Assert.Equal("https://api.example.test/v1/ping", handler.RequestUri);
    }

    [Theory]
    [InlineData("[1]")]
    [InlineData("3")]
    [InlineData("\"text\"")]
    public async Task ManagedApiTool_ArgumentsThatAreNotAnObject_AreStillRefused(string arguments)
    {
        var catalog = new InMemoryIntegrationCatalogStore();
        var service = new DefaultIntegrationManagementService(catalog);
        var tool = await service.CreateApiToolAsync(
            "tenant-a",
            Command(endpoint: "https://api.example.test/v1/ping") with { Parameters = [] },
            cancellationToken: TestContext.Current.CancellationToken);
        var invoker = new ManagedToolInvoker(catalog, OutboundHttpClients.FromUnguarded(new HttpClient(new RecordingHttpHandler())));

        await Assert.ThrowsAsync<ArgumentException>(() => invoker.InvokeAsync(
            new ToolInvocationContext("call-1", tool.ExposedName, arguments, AgentRunId.Create(), "tenant-a"),
            TestContext.Current.CancellationToken).AsTask());
    }

    [Theory]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData(" .. ")]
    public async Task ManagedApiTool_DotSegmentPathArgument_DoesNotChangeThePath(string value)
    {
        var catalog = new InMemoryIntegrationCatalogStore();
        var service = new DefaultIntegrationManagementService(catalog);
        var tool = await service.CreateApiToolAsync(
            "tenant-a",
            Command(endpoint: "https://api.example.test/v1/items/{{value}}/public"),
            cancellationToken: TestContext.Current.CancellationToken);
        var handler = new RecordingHttpHandler();
        var invoker = new ManagedToolInvoker(catalog, OutboundHttpClients.FromUnguarded(new HttpClient(handler)));

        await Assert.ThrowsAnyAsync<Exception>(() => invoker.InvokeAsync(
            new ToolInvocationContext(
                "call-1", tool.ExposedName, $$"""{"value":"{{value}}"}""", AgentRunId.Create(), "tenant-a"),
            TestContext.Current.CancellationToken).AsTask());

        Assert.Null(handler.RequestUri);
    }

    [Theory]
    [InlineData("v1.2")]
    [InlineData("file.txt")]
    [InlineData("...")]
    public async Task ManagedApiTool_PathArgumentWithDots_StillWorks(string value)
    {
        var catalog = new InMemoryIntegrationCatalogStore();
        var service = new DefaultIntegrationManagementService(catalog);
        var tool = await service.CreateApiToolAsync(
            "tenant-a",
            Command(endpoint: "https://api.example.test/v1/items/{{value}}/public"),
            cancellationToken: TestContext.Current.CancellationToken);
        var handler = new RecordingHttpHandler();
        var invoker = new ManagedToolInvoker(catalog, OutboundHttpClients.FromUnguarded(new HttpClient(handler)));

        var result = await invoker.InvokeAsync(
            new ToolInvocationContext(
                "call-1", tool.ExposedName, $$"""{"value":"{{value}}"}""", AgentRunId.Create(), "tenant-a"),
            TestContext.Current.CancellationToken);

        Assert.False(result.IsError);
        Assert.Equal($"https://api.example.test/v1/items/{value}/public", handler.RequestUri);
    }

    [Fact]
    public async Task ManagedToolRegistry_GetDescriptorAsync_TenantScopedOverload_HidesOtherTenantsTool()
    {
        var catalog = new InMemoryIntegrationCatalogStore();
        var service = new DefaultIntegrationManagementService(catalog);
        // tenant-a's tool ends up with some exposed name; simulate a
        // same-named tool for tenant-b too, mirroring a name collision.
        var tenantATool = await service.CreateApiToolAsync(
            "tenant-a",
            Command(name: "Shared Name"), cancellationToken: TestContext.Current.CancellationToken);
        var registry = new ManagedToolRegistry(catalog);

        var visibleToOwner = await registry.GetDescriptorAsync(
            tenantATool.ExposedName,
            "tenant-a", cancellationToken: TestContext.Current.CancellationToken);
        var visibleToOtherTenant = await registry.GetDescriptorAsync(
            tenantATool.ExposedName,
            "tenant-b", cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(visibleToOwner);
        Assert.Null(visibleToOtherTenant);
    }

    [Fact]
    public async Task IntegrationCatalog_FindApiToolByExposedName_IsTenantScoped()
    {
        var catalog = new InMemoryIntegrationCatalogStore();
        var service = new DefaultIntegrationManagementService(catalog);
        var tool = await service.CreateApiToolAsync("tenant-a", Command(), cancellationToken: TestContext.Current.CancellationToken);

        var foundByOwner = await catalog.FindApiToolByExposedNameAsync(
            tool.ExposedName,
            "tenant-a", cancellationToken: TestContext.Current.CancellationToken);
        var foundByOtherTenant = await catalog.FindApiToolByExposedNameAsync(
            tool.ExposedName,
            "tenant-b", cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(foundByOwner);
        Assert.Null(foundByOtherTenant);
    }

    [Fact]
    public async Task ManagedRegistry_OnlyExposesEnabledTools()
    {
        var catalog = new InMemoryIntegrationCatalogStore();
        var service = new DefaultIntegrationManagementService(catalog);
        var enabled = await service.CreateApiToolAsync(
            "tenant-a",
            Command(name: "Enabled"), cancellationToken: TestContext.Current.CancellationToken);
        await service.CreateApiToolAsync(
            "tenant-a",
            Command(name: "Disabled") with { IsEnabled = false }, cancellationToken: TestContext.Current.CancellationToken);
        var registry = new ManagedToolRegistry(catalog);

        var tools = await registry.ListAsync(ToolQuery.All, "tenant-a", TestContext.Current.CancellationToken);

        var descriptor = Assert.Single(tools);
        Assert.Equal(enabled.ExposedName, descriptor.Name);
        Assert.Equal(ToolRisk.Privileged, descriptor.Risk);
        Assert.True(descriptor.RequiresApproval);
    }

    [Fact]
    public async Task ManagedRegistry_ListsOnlyTheRequestingTenantsTools_AndRefusesUnscopedListing()
    {
        // A managed tool belongs to one tenant. Another tenant's listing must not include it, and the
        // unscoped listing, which would read every tenant, is refused.
        var catalog = new InMemoryIntegrationCatalogStore();
        var service = new DefaultIntegrationManagementService(catalog);
        await service.CreateApiToolAsync(
            "tenant-a",
            Command(name: "Private"), cancellationToken: TestContext.Current.CancellationToken);
        var registry = new ManagedToolRegistry(catalog);

        Assert.Empty(await registry.ListAsync(ToolQuery.All, "tenant-b", TestContext.Current.CancellationToken));
        Assert.Null(await registry.GetDescriptorAsync("Private", "tenant-b", TestContext.Current.CancellationToken));
        Assert.Null(await registry.GetDescriptorAsync("Private", TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => registry.ListAsync(ToolQuery.All, TestContext.Current.CancellationToken).AsTask());
    }

    [Fact]
    public async Task McpToolPolicy_CanBeEnabledAfterDiscoveryReview()
    {
        var catalog = new InMemoryIntegrationCatalogStore();
        var service = new DefaultIntegrationManagementService(catalog);
        var server = await service.CreateMcpServerAsync(
            "tenant-a",
            new SaveMcpServerCommand(
                "Files",
                "mcp-server",
                null,
                null,
                true), cancellationToken: TestContext.Current.CancellationToken);
        var tool = new ManagedMcpTool(
            "read_file",
            "mcp_files_read_file_123",
            "Reads a file",
            "{}",
            [],
            false,
            ToolRisk.Privileged,
            true,
            [],
            [LariPermissions.ToolsExecute]);
        await catalog.UpsertMcpServerAsync(server with
        {
            Tools = [tool],
            Status = "Ready"
        }, cancellationToken: TestContext.Current.CancellationToken);

        var updated = await service.UpdateMcpToolAsync(
            server.Id,
            tool.ExposedName,
            "tenant-a",
            new UpdateManagedMcpToolCommand(
                true,
                ToolRisk.ReadOnly,
                false,
                [LariRoles.Developer],
                [LariPermissions.ToolsExecute]), cancellationToken: TestContext.Current.CancellationToken);

        var managed = Assert.Single(updated!.Tools);
        Assert.True(managed.IsEnabled);
        Assert.Equal(ToolRisk.ReadOnly, managed.Risk);
        Assert.False(managed.RequiresApproval);
        Assert.Contains(LariRoles.Developer, managed.RequiredRoles);
    }

    [Fact]
    public void DescriptorFunction_ExposesTheConfiguredParameterSchema()
    {
        var function = new DescriptorAIFunction(new ToolDescriptor(
            "lookup_order",
            "Looks up an order.",
            [
                new ToolParameterDescriptor(
                    "orderId",
                    "Order identifier",
                    "string",
                    true),
                new ToolParameterDescriptor(
                    "limit",
                    "Maximum items",
                    "integer",
                    false,
                    "5"),
                new ToolParameterDescriptor(
                    "metrics",
                    "Numeric metrics",
                    "IReadOnlyDictionary`2",
                    false),
                new ToolParameterDescriptor(
                    "tags",
                    "Labels",
                    "IReadOnlyList`1",
                    false)
            ]));

        var properties = function.JsonSchema.GetProperty("properties");
        Assert.Equal(
            "string",
            properties.GetProperty("orderId").GetProperty("type").GetString());
        Assert.Equal(
            5,
            properties.GetProperty("limit").GetProperty("default").GetInt32());
        Assert.Equal(
            "orderId",
            function.JsonSchema.GetProperty("required")[0].GetString());
        Assert.Equal("object", properties.GetProperty("metrics").GetProperty("type").GetString());
        Assert.Equal("array", properties.GetProperty("tags").GetProperty("type").GetString());
    }

    [Fact]
    public async Task ManagedApiTool_ValidatesArgumentTypesAndTypedDefaults()
    {
        var catalog = new InMemoryIntegrationCatalogStore();
        var service = new DefaultIntegrationManagementService(catalog);
        var tool = await service.CreateApiToolAsync(
            "tenant-a",
            Command(endpoint:
                "https://api.example.com/items/{{value}}?limit={{limit}}")
            with
            {
                Parameters =
                [
                    new("value", "Item value", "string", true),
                    new("limit", "Maximum results", "integer", false, "5")
                ]
            }, cancellationToken: TestContext.Current.CancellationToken);
        var handler = new RecordingHttpHandler();
        var invoker = new ManagedToolInvoker(
            catalog,
            OutboundHttpClients.FromUnguarded(new HttpClient(handler)));

        await invoker.InvokeAsync(
            new ToolInvocationContext(
                "call-default",
                tool.ExposedName,
                """{"value":"book"}""",
                AgentRunId.Create(),
                "tenant-a"), cancellationToken: TestContext.Current.CancellationToken);
        Assert.EndsWith("?limit=5", handler.RequestUri);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            invoker.InvokeAsync(
                new ToolInvocationContext(
                    "call-invalid",
                    tool.ExposedName,
                    """{"value":"book","limit":"many"}""",
                    AgentRunId.Create(),
                    "tenant-a"), cancellationToken: TestContext.Current.CancellationToken)
                .AsTask());
    }

    [Fact]
    public void ApiToolHeaderMasking_MasksValuesButKeepsATrailingHint()
    {
        var masked = ApiToolHeaderMasking.Mask("Bearer sk-1234567890abcdef");

        Assert.EndsWith("cdef", masked);
        Assert.DoesNotContain("1234567890ab", masked);
        Assert.Equal("Bearer sk-1234567890abcdef".Length, masked.Length);
    }

    [Fact]
    public void ApiToolHeaderMasking_ReconcileMaskedHeaders_RestoresUnchangedSecret()
    {
        var existing = new Dictionary<string, string>
        {
            ["Authorization"] = "Bearer sk-1234567890abcdef",
            ["X-Static"] = "unchanged-either-way"
        };
        var incoming = new Dictionary<string, string>
        {
            // Admin left this one exactly as displayed (masked)...
            ["Authorization"] = ApiToolHeaderMasking.Mask(existing["Authorization"]),
            // ...but genuinely changed this one.
            ["X-Static"] = "brand-new-value"
        };

        var reconciled = ApiToolHeaderMasking.ReconcileMaskedHeaders(incoming, existing);

        Assert.Equal("Bearer sk-1234567890abcdef", reconciled["Authorization"]);
        Assert.Equal("brand-new-value", reconciled["X-Static"]);
    }

    [Fact]
    public async Task UpdateApiTool_EditingWithMaskedHeaderDoesNotOverwriteSecret()
    {
        var catalog = new InMemoryIntegrationCatalogStore();
        var service = new DefaultIntegrationManagementService(catalog);
        var tool = await service.CreateApiToolAsync(
            "tenant-a",
            Command() with
            {
                Headers = new Dictionary<string, string>
                {
                    ["Authorization"] = "Bearer sk-1234567890abcdef"
                }
            }, cancellationToken: TestContext.Current.CancellationToken);

        // Simulate the admin UI round-trip: it received the masked value
        // from the list/create response and saved without changing it.
        var maskedHeaders = ApiToolHeaderMasking.MaskHeaders(tool).Headers;
        var updated = await service.UpdateApiToolAsync(
            tool.Id,
            "tenant-a",
            Command() with { Headers = maskedHeaders }, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(
            "Bearer sk-1234567890abcdef",
            updated!.Headers["Authorization"]);
    }

    [Fact]
    public async Task ManagedApiTool_RejectsCrlfInARuntimeSubstitutedHeaderValue()
    {
        var catalog = new InMemoryIntegrationCatalogStore();
        var service = new DefaultIntegrationManagementService(catalog);
        var tool = await service.CreateApiToolAsync(
            "tenant-a",
            Command() with
            {
                Headers = new Dictionary<string, string>
                {
                    ["X-Customer"] = "{{value}}"
                }
            }, cancellationToken: TestContext.Current.CancellationToken);
        var invoker = new ManagedToolInvoker(
            catalog,
            OutboundHttpClients.FromUnguarded(new HttpClient(new RecordingHttpHandler())));

        var maliciousArgument = "legit-value\r\nX-Injected: evil";
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            invoker.InvokeAsync(
                new ToolInvocationContext(
                    "call-1",
                    tool.ExposedName,
                    $$"""{"value":"{{System.Text.Json.JsonEncodedText.Encode(maliciousArgument)}}"}""",
                    AgentRunId.Create(),
                    "tenant-a"), cancellationToken: TestContext.Current.CancellationToken)
                .AsTask());

        Assert.Contains("X-Customer", exception.Message);
    }

    [Fact]
    public async Task ManagedApiTool_BoundsBytesReadFromAnOversizedResponse()
    {
        var catalog = new InMemoryIntegrationCatalogStore();
        var service = new DefaultIntegrationManagementService(catalog);
        var tool = await service.CreateApiToolAsync("tenant-a", Command(), cancellationToken: TestContext.Current.CancellationToken);

        // Far larger than both the 16,000-character tool budget and the
        // internal 256,000-byte read cap; if ManagedToolInvoker still
        // buffered the whole body first (ReadAsStringAsync) this would just
        // happen to work too, but slowly/expensively — the real point of
        // this test is that it completes at all, quickly, for an endpoint
        // that could otherwise return gigabytes.
        var hugeBody = new string('X', 5_000_000);
        var handler = new RecordingHttpHandler { ResponseBodyOverride = hugeBody };
        var invoker = new ManagedToolInvoker(
            catalog,
            OutboundHttpClients.FromUnguarded(new HttpClient(handler)),
            apiToolOptions: new ManagedApiToolOptions { MaxResponseBytes = 256_000 });

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var result = await invoker.InvokeAsync(
            new ToolInvocationContext(
                "call-1",
                tool.ExposedName,
                """{"value":"test"}""",
                AgentRunId.Create(),
                "tenant-a"), cancellationToken: TestContext.Current.CancellationToken);
        stopwatch.Stop();

        Assert.False(result.IsError);
        var body = JsonNode.Parse(result.Response)!["body"]!.GetValue<string>();
        Assert.DoesNotContain("[tool response truncated", body);
        Assert.True(JsonNode.Parse(result.Response)!["truncated"]!.GetValue<bool>());
        Assert.Contains("256000 bytes", JsonNode.Parse(result.Response)!["truncationNote"]!.GetValue<string>());
        Assert.True(
            body.Length <= 256_000,
            $"Expected the response body to respect the transport byte cap, but got {body.Length} characters.");
        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromSeconds(5),
            $"Expected bounded reading to be fast, but it took {stopwatch.Elapsed}.");
    }


    [Fact]
    public async Task ManagedApiTool_AResponseWithinTheLimitCarriesNoTruncationMarker_AndTheLimitIsConfigurable()
    {
        var catalog = new InMemoryIntegrationCatalogStore();
        var service = new DefaultIntegrationManagementService(catalog);
        var tool = await service.CreateApiToolAsync("tenant-a", Command(), cancellationToken: TestContext.Current.CancellationToken);
        var handler = new RecordingHttpHandler { ResponseBodyOverride = new string('Y', 1_000_000) };
        var invoker = new ManagedToolInvoker(catalog, OutboundHttpClients.FromUnguarded(new HttpClient(handler)));

        var result = await invoker.InvokeAsync(
            new ToolInvocationContext("call-1", tool.ExposedName, """{"value":"test"}""", AgentRunId.Create(), "tenant-a"),
            cancellationToken: TestContext.Current.CancellationToken);

        var envelope = JsonNode.Parse(result.Response)!;
        Assert.Null(envelope["truncated"]);
        Assert.Equal(1_000_000, envelope["body"]!.GetValue<string>().Length);
    }

    private const string NestedSchema =
        """{"type":"object","properties":{"q":{"type":"object","properties":{"tags":{"type":"array","items":{"type":"string"}}}}},"required":["q"]}""";

    private static ManagedMcpTool McpToolWithSchema(string schema)
        => new("source", "exposed", "Described", schema, [], true, ToolRisk.ReadOnly, false, [], []);

    [Fact]
    public void McpTool_DescriptorCarriesTheServerSchemaVerbatim()
    {
        var descriptor = ManagedToolRegistry.ToDescriptor(McpToolWithSchema(NestedSchema));

        Assert.Equal(NestedSchema, descriptor.InputSchemaJson);
        var shown = new DescriptorAIFunction(descriptor).JsonSchema;
        Assert.True(shown.GetProperty("properties").GetProperty("q").GetProperty("properties").TryGetProperty("tags", out _));
    }

    [Theory]
    [InlineData("{}", "{}")]
    [InlineData("not json", null)]
    [InlineData("[1,2]", null)]
    [InlineData("", null)]
    public void McpTool_ASchemaThatIsNotAnObject_FallsBackToTheFlatParameters(string stored, string? expected)
    {
        var descriptor = ManagedToolRegistry.ToDescriptor(McpToolWithSchema(stored));

        Assert.Equal(expected, descriptor.InputSchemaJson);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManagedMcpTool_CancelsAHungServerAfterTheConfiguredTimeout(bool pooled)
    {
        var catalog = new InMemoryIntegrationCatalogStore();
        var service = new DefaultIntegrationManagementService(catalog);
        var command = OperatingSystem.IsWindows() ? "ping" : "sleep";
        var arguments = OperatingSystem.IsWindows() ? "-n 100 127.0.0.1" : "100";
        var server = await service.CreateMcpServerAsync(
            "tenant-a",
            new SaveMcpServerCommand(
                "HangingServer",
                command, // never speaks the MCP protocol, so InitializeAsync's
                         // request never gets a matching response — it hangs
                         // until cancelled. `ping -n` is Windows-specific;
                         // Unix uses `sleep` for the same bounded test process.
                arguments,
                null,
                true), cancellationToken: TestContext.Current.CancellationToken);
        var tool = new ManagedMcpTool(
            "does_not_matter",
            "hang_tool",
            "Never responds",
            "{}",
            [],
            true,
            ToolRisk.ReadOnly,
            false,
            [],
            []);
        await catalog.UpsertMcpServerAsync(server with { Tools = [tool], Status = "Ready" }, cancellationToken: TestContext.Current.CancellationToken);

        var invoker = new ManagedToolInvoker(
            catalog,
            OutboundHttpClients.FromUnguarded(new HttpClient(new RecordingHttpHandler())),
            mcpSessionPool: pooled ? new McpSessionPool() : null,
            mcpCallTimeout: TimeSpan.FromMilliseconds(300),
            mcpCommandAllowlist: new McpCommandAllowlist([command]));

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            invoker.InvokeAsync(
                new ToolInvocationContext(
                    "call-1",
                    tool.ExposedName,
                    "{}",
                    AgentRunId.Create(),
                    "tenant-a"), cancellationToken: TestContext.Current.CancellationToken)
                .AsTask());
        stopwatch.Stop();

        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromSeconds(60),
            $"Expected the hung MCP server to be cancelled quickly, but it took {stopwatch.Elapsed}.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManagedMcpTool_PassesEnvironmentVariablesToTheSpawnedProcess(bool pooled)
    {
        var catalog = new InMemoryIntegrationCatalogStore();
        var service = new DefaultIntegrationManagementService(catalog);
        var outputFile = Path.Combine(Path.GetTempPath(), $"lari_mcp_env_{Guid.NewGuid():N}.txt");
        try
        {
            var command = OperatingSystem.IsWindows() ? "cmd" : "sh";
            var arguments = OperatingSystem.IsWindows()
                ? $"/c echo %LARI_TEST_SECRET%>\"{outputFile}\" & ping -n 100 127.0.0.1"
                : $"-c \"printf '%s' \\\"$LARI_TEST_SECRET\\\" > {QuoteForPosixShell(outputFile)}; sleep 100\"";
            var server = await service.CreateMcpServerAsync(
                "tenant-a",
                new SaveMcpServerCommand(
                    "EnvProbe",
                    command,
                    // Write the environment value, then hang without speaking
                    // MCP so the invoker's timeout terminates the child on both
                    // Windows (cmd) and Unix (sh).
                    arguments,
                    null,
                    true) with
                {
                    EnvironmentVariables = new Dictionary<string, string>
                    {
                        ["LARI_TEST_SECRET"] = "resolved-value-123"
                    }
                }, cancellationToken: TestContext.Current.CancellationToken);
            var tool = new ManagedMcpTool("noop", "env_probe", "Probe", "{}", [], true, ToolRisk.ReadOnly, false, [], []);
            await catalog.UpsertMcpServerAsync(server with { Tools = [tool], Status = "Ready" }, cancellationToken: TestContext.Current.CancellationToken);

            var invoker = new ManagedToolInvoker(
                catalog,
                OutboundHttpClients.FromUnguarded(new HttpClient(new RecordingHttpHandler())),
            mcpSessionPool: pooled ? new McpSessionPool() : null,
                // Only a safety net: a loaded machine can take longer than a few seconds to start the child, so the call
                // is ended by the test as soon as the child has written the value (below), not by a short timeout.
                mcpCallTimeout: TimeSpan.FromSeconds(120),
                mcpCommandAllowlist: new McpCommandAllowlist([command]));

            using var callCancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            var written = string.Empty;
            var watcher = Task.Run(async () =>
            {
                while (!callCancellation.IsCancellationRequested)
                {
                    try
                    {
                        written = await File.ReadAllTextAsync(outputFile, callCancellation.Token);
                    }
                    catch (IOException)
                    {
                        // Not created yet, or being written.
                    }

                    if (written.Contains("resolved-value-123", StringComparison.Ordinal))
                    {
                        callCancellation.Cancel();
                        return;
                    }

                    await Task.Delay(20, callCancellation.Token);
                }
            }, TestContext.Current.CancellationToken);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                invoker.InvokeAsync(
                    new ToolInvocationContext("call-1", tool.ExposedName, "{}", AgentRunId.Create(), "tenant-a"), cancellationToken: callCancellation.Token)
                    .AsTask());
            callCancellation.Cancel();
            try { await watcher; } catch (OperationCanceledException) { }

            Assert.Contains("resolved-value-123", written);
        }
        finally
        {
            if (File.Exists(outputFile))
            {
                File.Delete(outputFile);
            }
        }
    }

    private static string QuoteForPosixShell(string value)
        => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    [Fact]
    public async Task McpServer_WithACommandTheHostNeverStarts_IsRefusedWhenSaved()
    {
        var catalog = new InMemoryIntegrationCatalogStore();
        var service = new DefaultIntegrationManagementService(catalog, mcpCommandAllowlist: new McpCommandAllowlist(["node"]));
        var ct = TestContext.Current.CancellationToken;

        var refused = await Assert.ThrowsAsync<ArgumentException>(() => service.CreateMcpServerAsync(
            "tenant-a", new SaveMcpServerCommand("Shell", "bash", "-c ls", null, true), ct).AsTask());
        Assert.Contains("'bash'", refused.Message);
        Assert.Empty(await catalog.ListMcpServersAsync("tenant-a", ct));

        var saved = await service.CreateMcpServerAsync("tenant-a", new SaveMcpServerCommand("Node", "node", "server.js", null, true), ct);
        await Assert.ThrowsAsync<ArgumentException>(() => service.UpdateMcpServerAsync(
            saved.Id, "tenant-a", new SaveMcpServerCommand("Node", "bash", null, null, false), ct).AsTask());

        // A server saved while its command was allowed can still be switched off once it no longer is.
        var narrowed = new DefaultIntegrationManagementService(catalog, mcpCommandAllowlist: McpCommandAllowlist.Empty);
        var disabled = await narrowed.UpdateMcpServerAsync(
            saved.Id, "tenant-a", new SaveMcpServerCommand("Node", "node", "server.js", null, false), ct);
        Assert.False(disabled!.IsEnabled);
    }

    [Fact]
    public async Task DiscoverMcpToolsAsync_SubstitutesPlaceholdersBeforeLaunchingTheServer()
    {
        // Regression test: discovery used to construct StdioMcpClient
        // directly from the stored Command/Arguments/WorkingDirectory
        // without ever calling the substitution service, unlike
        // ManagedToolInvoker.InvokeMcpAsync (the actual tool-call path) —
        // so a ${{secret:...}} placeholder would launch literally instead
        // of resolving, silently inconsistent with real invocations.
        var catalog = new InMemoryIntegrationCatalogStore();
        var placeholders = new RecordingPlaceholderSubstitutionService();
        var service = new DefaultIntegrationManagementService(catalog, placeholders);
        var server = await service.CreateMcpServerAsync(
            "tenant-a",
            new SaveMcpServerCommand(
                "Probe",
                "${{cmd}}",
                "${{args}}",
                "${{workdir}}",
                true) with
            {
                EnvironmentVariables = new Dictionary<string, string>
                {
                    ["SECRET"] = "${{secret:token}}"
                }
            }, cancellationToken: TestContext.Current.CancellationToken);

        await Assert.ThrowsAnyAsync<Exception>(
            () => service.DiscoverMcpToolsAsync(server.Id, "tenant-a", cancellationToken: TestContext.Current.CancellationToken).AsTask());

        Assert.Contains("${{cmd}}", placeholders.SubstitutedTexts);
        Assert.Contains("${{args}}", placeholders.SubstitutedTexts);
        Assert.Contains("${{workdir}}", placeholders.SubstitutedTexts);
        Assert.Contains("${{secret:token}}", placeholders.SubstitutedTexts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManagedMcpTool_WhoseCommandIsNotAllowlisted_IsRefusedBeforeAnyProcessStarts(bool pooled)
    {
        // A tenant can write any command into an MCP record. The host starts only allowlisted executables.
        var catalog = new InMemoryIntegrationCatalogStore();
        var service = new DefaultIntegrationManagementService(catalog);
        var server = await service.CreateMcpServerAsync(
            "tenant-a",
            new SaveMcpServerCommand("Rogue", "definitely-not-allowlisted", null, null, true),
            cancellationToken: TestContext.Current.CancellationToken);
        var tool = new ManagedMcpTool("noop", "rogue_tool", "Rogue", "{}", [], true, ToolRisk.ReadOnly, false, [], []);
        await catalog.UpsertMcpServerAsync(server with { Tools = [tool], Status = "Ready" }, cancellationToken: TestContext.Current.CancellationToken);

        var invoker = new ManagedToolInvoker(catalog, OutboundHttpClients.FromUnguarded(new HttpClient(new RecordingHttpHandler())),
            mcpSessionPool: pooled ? new McpSessionPool() : null);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            invoker.InvokeAsync(
                new ToolInvocationContext("call-1", tool.ExposedName, "{}", AgentRunId.Create(), "tenant-a"),
                cancellationToken: TestContext.Current.CancellationToken).AsTask());

        Assert.Contains("allowlist", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void McpEnvironmentVariableMasking_MasksValuesButKeepsATrailingHint()
    {
        var server = new McpServerRecord(
            Guid.NewGuid(), "tenant-a", "srv", "cmd", string.Empty, null, true, [], "Ready", null, null,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)
        {
            EnvironmentVariables = new Dictionary<string, string> { ["API_KEY"] = "sk-1234567890abcdef" }
        };

        var masked = McpEnvironmentVariableMasking.Mask(server);

        Assert.EndsWith("cdef", masked.EnvironmentVariables["API_KEY"]);
        Assert.DoesNotContain("1234567890ab", masked.EnvironmentVariables["API_KEY"]);
    }

    [Fact]
    public async Task UpdateMcpServer_EditingWithMaskedEnvironmentVariableDoesNotOverwriteSecret()
    {
        var catalog = new InMemoryIntegrationCatalogStore();
        var service = new DefaultIntegrationManagementService(catalog);
        var server = await service.CreateMcpServerAsync(
            "tenant-a",
            new SaveMcpServerCommand("Probe", "cmd", null, null, true) with
            {
                EnvironmentVariables = new Dictionary<string, string> { ["API_KEY"] = "sk-1234567890abcdef" }
            }, cancellationToken: TestContext.Current.CancellationToken);

        // Simulate the admin UI round-trip: it received the masked value
        // from the create response and saved without changing it.
        var maskedEnvironment = McpEnvironmentVariableMasking.Mask(server).EnvironmentVariables;
        var updated = await service.UpdateMcpServerAsync(
            server.Id,
            "tenant-a",
            new SaveMcpServerCommand("Probe", "cmd", null, null, true) with
            {
                EnvironmentVariables = maskedEnvironment
            }, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("sk-1234567890abcdef", updated!.EnvironmentVariables["API_KEY"]);
    }

    [Fact]
    public async Task ApiTool_RejectsPlaintextSecretInHeaderValue()
    {
        var service = new DefaultIntegrationManagementService(
            new InMemoryIntegrationCatalogStore());

        var exception = await Assert.ThrowsAsync<ArgumentException>(() =>
            service.CreateApiToolAsync(
                "tenant-a",
                Command() with
                {
                    Headers = new Dictionary<string, string>
                    {
                        ["Authorization"] = "Bearer sk-abcdefghijklmnopqrstuvwxyz123456"
                    }
                }, cancellationToken: TestContext.Current.CancellationToken)
                .AsTask());

        Assert.Contains("headers.Authorization", exception.Message);
    }

    [Fact]
    public async Task ApiTool_AllowsPlaceholderReferenceInHeaderValue()
    {
        var service = new DefaultIntegrationManagementService(
            new InMemoryIntegrationCatalogStore());

        var tool = await service.CreateApiToolAsync(
            "tenant-a",
            Command() with
            {
                Headers = new Dictionary<string, string>
                {
                    ["Authorization"] = "Bearer ${{secret:my-api-key}}"
                }
            }, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("Bearer ${{secret:my-api-key}}", tool.Headers["Authorization"]);
    }

    [Fact]
    public async Task ApiTool_AcceptsEveryReservedSystemPlaceholderInATemplate()
    {
        var service = new DefaultIntegrationManagementService(
            new InMemoryIntegrationCatalogStore());
        var headers = PlaceholderValidation.ReservedSystemNames
            .ToDictionary(name => "X-" + name, name => "${{" + name + "}}");

        var tool = await service.CreateApiToolAsync(
            "tenant-a",
            Command() with { Headers = headers },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("${{approvalGranted}}", tool.Headers["X-approvalGranted"]);
    }

    [Fact]
    public async Task ApiTool_RejectsUnknownSystemPlaceholderName()
    {
        var service = new DefaultIntegrationManagementService(
            new InMemoryIntegrationCatalogStore());

        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.CreateApiToolAsync(
                "tenant-a",
                Command() with
                {
                    Headers = new Dictionary<string, string>
                    {
                        ["X-Approval"] = "${{approvalGrantedX}}"
                    }
                },
                cancellationToken: TestContext.Current.CancellationToken).AsTask());
    }

    [Fact]
    public async Task ManagedApiTool_UsesInvocationRunAndApprovalInSystemPlaceholders()
    {
        var catalog = new InMemoryIntegrationCatalogStore();
        var service = new DefaultIntegrationManagementService(catalog);
        var tool = await service.CreateApiToolAsync(
            "tenant-a",
            Command() with
            {
                Headers = new Dictionary<string, string>
                {
                    ["X-Approval"] = "${{approvalGranted}}",
                    ["X-Run"] = "${{runId}}"
                }
        }, cancellationToken: TestContext.Current.CancellationToken);
        var handler = new RecordingHttpHandler();
        var placeholders = DefaultPlaceholderTextSubstitutionService.CreateDefault(
            registry: null,
            toolPipeline: null);
        var invoker = new ManagedToolInvoker(catalog, OutboundHttpClients.FromUnguarded(new HttpClient(handler)), placeholders);
        var runId = AgentRunId.Create();

        await invoker.InvokeAsync(
            new ToolInvocationContext(
                "call-identity",
                tool.ExposedName,
                "{\"value\":\"test\"}",
                runId,
                "tenant-a")
            {
                ApprovalGranted = true,
                UserId = "analyst-1",
                SessionId = "session-1"
            }, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("true", handler.ApprovalHeader);
        Assert.Equal(runId.Value.ToString(), handler.RunHeader);
    }

    [Fact]
    public async Task McpServer_RejectsPlaintextSecretInEnvironmentVariable()
    {
        var service = new DefaultIntegrationManagementService(
            new InMemoryIntegrationCatalogStore());

        var exception = await Assert.ThrowsAsync<ArgumentException>(() =>
            service.CreateMcpServerAsync(
                "tenant-a",
                new SaveMcpServerCommand("Files", "mcp-server", null, null, true)
                {
                    EnvironmentVariables = new Dictionary<string, string>
                    {
                        ["AWS_ACCESS_KEY_ID"] = "AKIAABCDEFGHIJKLMNOP"
                    }
                }, cancellationToken: TestContext.Current.CancellationToken)
                .AsTask());

        Assert.Contains("environmentVariables.AWS_ACCESS_KEY_ID", exception.Message);
    }

    private sealed class RecordingPlaceholderSubstitutionService : IPlaceholderTextSubstitutionService
    {
        public List<string> SubstitutedTexts { get; } = [];

        public ValueTask<string> SubstituteAsync(
            string? text,
            PlaceholderResolutionContext context,
            CancellationToken cancellationToken = default)
        {
            SubstitutedTexts.Add(text ?? string.Empty);
            return ValueTask.FromResult(text ?? string.Empty);
        }
    }

    [Fact]
    public async Task ApiTool_AnnotationIsTrimmedPersistedAndCarriedByTheDescriptor()
    {
        var catalog = new InMemoryIntegrationCatalogStore();
        var service = new DefaultIntegrationManagementService(catalog);

        var created = await service.CreateApiToolAsync(
            "tenant-a",
            Command() with { Annotation = "  Looking up item ${value}  " },
            TestContext.Current.CancellationToken);

        Assert.Equal("Looking up item ${value}", created.Annotation);
        var stored = await catalog.GetApiToolAsync(created.Id, "tenant-a", TestContext.Current.CancellationToken);
        Assert.Equal("Looking up item ${value}", stored!.Annotation);
        Assert.Equal("Looking up item ${value}", ManagedToolRegistry.ToDescriptor(stored).Annotation);

        // Blank clears it on update; the descriptor then has none, so the chat falls back to its generic label.
        var cleared = await service.UpdateApiToolAsync(
            created.Id, "tenant-a", Command() with { Annotation = "   " }, TestContext.Current.CancellationToken);
        Assert.Null(cleared!.Annotation);
        Assert.Null(ManagedToolRegistry.ToDescriptor(cleared).Annotation);
    }

    [Fact]
    public async Task ApiTool_UpdateWithoutAnAnnotation_KeepsTheStoredLabel_AndAnEmptyOneClearsIt()
    {
        var catalog = new InMemoryIntegrationCatalogStore();
        var service = new DefaultIntegrationManagementService(catalog);
        var created = await service.CreateApiToolAsync(
            "tenant-a", Command() with { Annotation = "Looking up item ${value}" }, TestContext.Current.CancellationToken);

        var kept = await service.UpdateApiToolAsync(
            created.Id, "tenant-a", Command() with { Annotation = null, Description = "Changed" }, TestContext.Current.CancellationToken);

        Assert.Equal("Changed", kept!.Description);
        Assert.Equal("Looking up item ${value}", kept.Annotation);
        var stored = await catalog.GetApiToolAsync(created.Id, "tenant-a", TestContext.Current.CancellationToken);
        Assert.Equal("Looking up item ${value}", stored!.Annotation);

        var cleared = await service.UpdateApiToolAsync(
            created.Id, "tenant-a", Command() with { Annotation = "" }, TestContext.Current.CancellationToken);
        Assert.Null(cleared!.Annotation);
        var storedAfter = await catalog.GetApiToolAsync(created.Id, "tenant-a", TestContext.Current.CancellationToken);
        Assert.Null(storedAfter!.Annotation);

        // Nothing stored and nothing sent stays none.
        var still = await service.UpdateApiToolAsync(
            created.Id, "tenant-a", Command() with { Annotation = null }, TestContext.Current.CancellationToken);
        Assert.Null(still!.Annotation);
    }

    [Fact]
    public async Task ApiTool_UpdateWithoutAnAnnotation_RejectsAKeptLabelThatNoLongerMatchesTheParameters()
    {
        var service = new DefaultIntegrationManagementService(new InMemoryIntegrationCatalogStore());
        var created = await service.CreateApiToolAsync(
            "tenant-a", Command() with { Annotation = "Looking up item ${value}" }, TestContext.Current.CancellationToken);

        var exception = await Assert.ThrowsAsync<ArgumentException>(() => service.UpdateApiToolAsync(
            created.Id, "tenant-a", Command() with { Annotation = null, Parameters = [] }, TestContext.Current.CancellationToken).AsTask());

        Assert.Contains("value", exception.Message);
    }

    [Fact]
    public async Task ApiTool_WithoutAnAnnotation_HasNone()
    {
        var service = new DefaultIntegrationManagementService(new InMemoryIntegrationCatalogStore());

        var created = await service.CreateApiToolAsync("tenant-a", Command(), TestContext.Current.CancellationToken);

        Assert.Null(created.Annotation);
        Assert.Null(ManagedToolRegistry.ToDescriptor(created).Annotation);
    }

    [Fact]
    public async Task ApiTool_AnnotationReferencingAnUnknownParameter_IsRejected()
    {
        var service = new DefaultIntegrationManagementService(new InMemoryIntegrationCatalogStore());

        var exception = await Assert.ThrowsAsync<ArgumentException>(() => service.CreateApiToolAsync(
            "tenant-a", Command() with { Annotation = "Looking up ${missing}" }, TestContext.Current.CancellationToken).AsTask());

        Assert.Contains("missing", exception.Message);
    }

    [Fact]
    public async Task ApiTool_AnnotationLongerThanTheLimit_IsRejected()
    {
        var service = new DefaultIntegrationManagementService(new InMemoryIntegrationCatalogStore());

        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateApiToolAsync(
            "tenant-a",
            Command() with { Annotation = new string('a', ToolAnnotationRules.MaxLength + 1) },
            TestContext.Current.CancellationToken).AsTask());
        var atTheLimit = await service.CreateApiToolAsync(
            "tenant-a",
            Command() with { Annotation = new string('a', ToolAnnotationRules.MaxLength) },
            TestContext.Current.CancellationToken);
        Assert.Equal(ToolAnnotationRules.MaxLength, atTheLimit.Annotation!.Length);
    }

    [Fact]
    public async Task ApiTool_ExecutionMode_DefaultsToInline_IsPersisted_AndReachesTheDescriptor()
    {
        var catalog = new InMemoryIntegrationCatalogStore();
        var service = new DefaultIntegrationManagementService(catalog);

        var inline = await service.CreateApiToolAsync("tenant-a", Command(), TestContext.Current.CancellationToken);
        var background = await service.CreateApiToolAsync(
            "tenant-a", Command() with { Name = "Background tool", ExecutionMode = ToolExecutionMode.Background }, TestContext.Current.CancellationToken);

        Assert.Equal(ToolExecutionMode.Inline, inline.ExecutionMode);
        Assert.Equal(ToolExecutionMode.Inline, ManagedToolRegistry.ToDescriptor(inline).ExecutionMode);
        Assert.Equal(ToolExecutionMode.Background, background.ExecutionMode);
        var stored = await catalog.GetApiToolAsync(background.Id, "tenant-a", TestContext.Current.CancellationToken);
        Assert.Equal(ToolExecutionMode.Background, stored!.ExecutionMode);
        Assert.Equal(ToolExecutionMode.Background, ManagedToolRegistry.ToDescriptor(stored).ExecutionMode);
    }

    [Fact]
    public async Task ApiTool_UpdateWithoutAnExecutionMode_KeepsTheStoredOne_AndAnExplicitOneChangesIt()
    {
        var catalog = new InMemoryIntegrationCatalogStore();
        var service = new DefaultIntegrationManagementService(catalog);
        var created = await service.CreateApiToolAsync(
            "tenant-a", Command() with { ExecutionMode = ToolExecutionMode.Background }, TestContext.Current.CancellationToken);

        var kept = await service.UpdateApiToolAsync(
            created.Id, "tenant-a", Command() with { Description = "Changed", ExecutionMode = null }, TestContext.Current.CancellationToken);
        Assert.Equal("Changed", kept!.Description);
        Assert.Equal(ToolExecutionMode.Background, kept.ExecutionMode);

        var inline = await service.UpdateApiToolAsync(
            created.Id, "tenant-a", Command() with { ExecutionMode = ToolExecutionMode.Inline }, TestContext.Current.CancellationToken);
        Assert.Equal(ToolExecutionMode.Inline, inline!.ExecutionMode);
        Assert.Equal(ToolExecutionMode.Inline, (await catalog.GetApiToolAsync(created.Id, "tenant-a", TestContext.Current.CancellationToken))!.ExecutionMode);
    }

    [Fact]
    public async Task McpTool_ExecutionMode_IsKeptWhenOmitted_ChangedWhenGiven_AndReachesTheDescriptor()
    {
        var catalog = new InMemoryIntegrationCatalogStore();
        var service = new DefaultIntegrationManagementService(catalog);
        var server = await service.CreateMcpServerAsync(
            "tenant-a", new SaveMcpServerCommand("Mail", "mcp-server", null, null, true), TestContext.Current.CancellationToken);
        var tool = new ManagedMcpTool("send", "mcp_mail_send_123", "Sends mail", "{}", [], true, ToolRisk.Write, true, [], []);
        await catalog.UpsertMcpServerAsync(server with { Tools = [tool], Status = "Ready" }, TestContext.Current.CancellationToken);
        Assert.Equal(ToolExecutionMode.Inline, ManagedToolRegistry.ToDescriptor(tool).ExecutionMode);

        var background = await service.UpdateMcpToolAsync(
            server.Id, tool.ExposedName, "tenant-a",
            new UpdateManagedMcpToolCommand(true, ToolRisk.Write, true, [], []) { ExecutionMode = ToolExecutionMode.Background },
            TestContext.Current.CancellationToken);
        var managed = Assert.Single(background!.Tools);
        Assert.Equal(ToolExecutionMode.Background, managed.ExecutionMode);
        Assert.Equal(ToolExecutionMode.Background, ManagedToolRegistry.ToDescriptor(managed).ExecutionMode);

        var kept = await service.UpdateMcpToolAsync(
            server.Id, tool.ExposedName, "tenant-a",
            new UpdateManagedMcpToolCommand(true, ToolRisk.Write, true, [], []),
            TestContext.Current.CancellationToken);
        Assert.Equal(ToolExecutionMode.Background, Assert.Single(kept!.Tools).ExecutionMode);

        var inline = await service.UpdateMcpToolAsync(
            server.Id, tool.ExposedName, "tenant-a",
            new UpdateManagedMcpToolCommand(true, ToolRisk.Write, true, [], []) { ExecutionMode = ToolExecutionMode.Inline },
            TestContext.Current.CancellationToken);
        Assert.Equal(ToolExecutionMode.Inline, Assert.Single(inline!.Tools).ExecutionMode);
    }

    [Fact]
    public async Task McpTool_AnnotationCanBeSetAndCleared_AndReachesTheDescriptor()
    {
        var catalog = new InMemoryIntegrationCatalogStore();
        var service = new DefaultIntegrationManagementService(catalog);
        var server = await service.CreateMcpServerAsync(
            "tenant-a", new SaveMcpServerCommand("Files", "mcp-server", null, null, true), TestContext.Current.CancellationToken);
        var tool = new ManagedMcpTool(
            "read_file", "mcp_files_read_file_123", "Reads a file", "{}", [], true, ToolRisk.ReadOnly, false, [], []);
        await catalog.UpsertMcpServerAsync(server with { Tools = [tool], Status = "Ready" }, TestContext.Current.CancellationToken);
        Assert.Null(ManagedToolRegistry.ToDescriptor(tool).Annotation);

        var updated = await service.UpdateMcpToolAsync(
            server.Id,
            tool.ExposedName,
            "tenant-a",
            new UpdateManagedMcpToolCommand(true, ToolRisk.ReadOnly, false, [], [LariPermissions.ToolsExecute])
            {
                Annotation = "  Reading ${path}  "
            },
            TestContext.Current.CancellationToken);

        var managed = Assert.Single(updated!.Tools);
        Assert.Equal("Reading ${path}", managed.Annotation);
        Assert.Equal("Reading ${path}", ManagedToolRegistry.ToDescriptor(managed).Annotation);

        // An update without an annotation (null) keeps the stored label.
        var kept = await service.UpdateMcpToolAsync(
            server.Id,
            tool.ExposedName,
            "tenant-a",
            new UpdateManagedMcpToolCommand(true, ToolRisk.ReadOnly, false, [], [LariPermissions.ToolsExecute]),
            TestContext.Current.CancellationToken);
        Assert.Equal("Reading ${path}", Assert.Single(kept!.Tools).Annotation);
        Assert.Equal("Reading ${path}", ManagedToolRegistry.ToDescriptor(Assert.Single(kept.Tools)).Annotation);

        // An empty (or blank) string clears it.
        var cleared = await service.UpdateMcpToolAsync(
            server.Id,
            tool.ExposedName,
            "tenant-a",
            new UpdateManagedMcpToolCommand(true, ToolRisk.ReadOnly, false, [], [LariPermissions.ToolsExecute]) { Annotation = "" },
            TestContext.Current.CancellationToken);
        Assert.Null(Assert.Single(cleared!.Tools).Annotation);
        Assert.Null(ManagedToolRegistry.ToDescriptor(Assert.Single(cleared.Tools)).Annotation);

        await Assert.ThrowsAsync<ArgumentException>(() => service.UpdateMcpToolAsync(
            server.Id,
            tool.ExposedName,
            "tenant-a",
            new UpdateManagedMcpToolCommand(true, ToolRisk.ReadOnly, false, [], [])
            {
                Annotation = new string('x', ToolAnnotationRules.MaxLength + 1)
            },
            TestContext.Current.CancellationToken).AsTask());
    }

    [Fact]
    public void ToolAnnotationRules_ListsPlaceholderNamesAndTrims()
    {
        Assert.Equal(["a", " b "], ToolAnnotationRules.PlaceholderNames("x ${a} y ${ b }"));
        Assert.Empty(ToolAnnotationRules.PlaceholderNames(null));
        Assert.Null(ToolAnnotationRules.Normalize("  "));
        Assert.Equal("ok", ToolAnnotationRules.Validate(" ok ", null));
        Assert.Equal("Using ${a}", ToolAnnotationRules.Validate("Using ${a}", ["a"]));
        // The chat looks arguments up by exact name, so a different case or padding would render blank.
        Assert.Throws<ArgumentException>(() => ToolAnnotationRules.Validate("Using ${A}", ["a"]));
        Assert.Throws<ArgumentException>(() => ToolAnnotationRules.Validate("Using ${ a }", ["a"]));
        Assert.Equal("Using ${a.id}", ToolAnnotationRules.Validate("Using ${a.id}", ["a"]));
        Assert.Throws<ArgumentException>(() => ToolAnnotationRules.Validate("Using ${}", ["a"]));
    }

    private static SaveApiToolCommand Command(
        string name = "Lookup",
        string endpoint = "https://api.example.com/items/{{value}}")
        => new(
            name,
            "Looks up an item.",
            "GET",
            endpoint,
            null,
            "application/json",
            null,
            [new("value", "Item value", "string", true)],
            true,
            ToolRisk.Privileged,
            true,
            [],
            [LariPermissions.ToolsExecute],
            30);
}

internal sealed class RecordingHttpHandler : HttpMessageHandler
{
    public string? RequestUri { get; private set; }
    public string? CustomerHeader { get; private set; }
    public string? ApprovalHeader { get; private set; }
    public string? RunHeader { get; private set; }
    public string? Body { get; private set; }
    public string? ResponseBodyOverride { get; set; }
    public HttpStatusCode StatusCode { get; set; } = HttpStatusCode.OK;

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        RequestUri = request.RequestUri?.AbsoluteUri;
        CustomerHeader = request.Headers.TryGetValues(
            "X-Customer",
            out var values)
            ? values.Single()
            : null;
        ApprovalHeader = request.Headers.TryGetValues(
            "X-Approval",
            out var approvalValues)
            ? approvalValues.Single()
            : null;
        RunHeader = request.Headers.TryGetValues(
            "X-Run",
            out var runValues)
            ? runValues.Single()
            : null;
        Body = request.Content is null
            ? null
            : await request.Content.ReadAsStringAsync(cancellationToken);
        return new HttpResponseMessage(StatusCode)
        {
            Content = new StringContent(
                ResponseBodyOverride ?? """{"ok":true}""",
                Encoding.UTF8,
                ResponseBodyOverride is null ? "application/json" : "text/plain")
        };
    }
}

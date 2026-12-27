using Lari.AI.Runtime.Security;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lari.AI.Core.Integrations.Mcp;
using Lari.AI.Core.Integrations.Domain;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Secrets.Domain;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Integrations;
using Lari.AI.Runtime.Integrations.Application;
using Lari.AI.Runtime.Integrations.Infrastructure.InMemory;
using Lari.AI.Runtime.Integrations.ManagedApi;
using Lari.AI.Runtime.Integrations.Mcp;
using Lari.AI.Runtime.Secrets.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Lari.AI.Runtime.Tests.Integrations.RemoteMcp;

public sealed class RemoteMcpIntegrationTests
{
    private const string Tenant = "tenant-a";
    private const string Secret = "fake-remote-secret-4242";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FakeEncryption : ISecretEncryptionService
    {
        public (string EncryptedValue, string Iv) Encrypt(string plainText)
            => (Convert.ToBase64String(Encoding.UTF8.GetBytes("enc:" + plainText)), "iv");

        public string Decrypt(string encryptedValue, string iv)
            => Encoding.UTF8.GetString(Convert.FromBase64String(encryptedValue))["enc:".Length..];
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly FakeEncryption _encryption = new();

        public Harness(McpRemoteOptions? options = null, bool withFactory = true)
        {
            Secrets = new IntegrationSecrets(Store, _encryption);
            Factory = withFactory ? new McpRemoteClientFactory(options ?? RemoteMcpTestSupport.Loopback(), Secrets) : null;
            Migrator = new IntegrationCredentialMigrator(Catalog, Secrets, [new InMemorySecurityAuditStore()], NullLogger<IntegrationCredentialMigrator>.Instance);
            Service = new DefaultIntegrationManagementService(
                Catalog, secrets: Secrets, credentialMigrator: Migrator, mcpRemote: Factory);
            Invoker = new ManagedToolInvoker(
                Catalog,
                OutboundHttpClients.FromUnguarded(new HttpClient()),
                mcpCallTimeout: TimeSpan.FromSeconds(20),
                mcpSessionPool: Pool,
                secrets: Secrets,
                credentialMigrator: Migrator,
                mcpRemote: Factory);
        }

        public InMemoryIntegrationCatalogStore Catalog { get; } = new();
        public InMemorySecretStore Store { get; } = new();
        public IntegrationSecrets Secrets { get; }
        public IntegrationCredentialMigrator Migrator { get; }
        public McpRemoteClientFactory? Factory { get; }
        public DefaultIntegrationManagementService Service { get; }
        public ManagedToolInvoker Invoker { get; }
        public McpSessionPool Pool { get; } = new();

        public async Task SetSecretAsync(string key, string value)
        {
            var (cipher, iv) = _encryption.Encrypt(value);
            var now = DateTimeOffset.UtcNow;
            await Store.UpsertAsync(new SecretRecord(Tenant, key, cipher, iv, now, now), Ct);
        }

        public Task<McpServerRecord> CreateAsync(string transport, string? url, ApiToolAuthentication? authentication = null)
            => Service.CreateMcpServerAsync(
                Tenant,
                new SaveMcpServerCommand("Remote", string.Empty, null, null, true)
                {
                    Transport = transport,
                    Url = url,
                    Authentication = authentication
                },
                Ct).AsTask();

        public async Task<(McpServerRecord Server, string ToolName)> EnabledToolAsync(McpServerRecord server)
        {
            var tool = new ManagedMcpTool("echo", "remote_echo", "Echo", "{}", [], true, ToolRisk.ReadOnly, false, [], []);
            var ready = server with { Tools = [tool], Status = "Ready" };
            await Catalog.UpsertMcpServerAsync(ready, Ct);
            return (ready, tool.ExposedName);
        }

        public Task<ToolInvocationResult> CallAsync(string toolName, string arguments = "{\"text\":\"hi\"}")
            => Invoker.InvokeAsync(new ToolInvocationContext("call-1", toolName, arguments, AgentRunId.Create(), Tenant), Ct).AsTask();

        public async ValueTask DisposeAsync()
        {
            await Pool.DisposeAsync();
            Factory?.Dispose();
        }
    }

    private static ApiToolAuthentication Bearer(string key = "remote-key") => new(ApiToolAuthenticationType.Bearer, key);

    [Fact]
    public async Task Create_StoresUrlAndAuthentication_AndLeavesStdioFieldsEmpty()
    {
        await using var h = new Harness();
        await h.SetSecretAsync("remote-key", Secret);

        var server = await h.CreateAsync("HTTP", " http://127.0.0.1:5000/mcp ", Bearer());

        Assert.Equal("http", server.Transport);
        Assert.Equal("http://127.0.0.1:5000/mcp", server.Url);
        Assert.Equal(ApiToolAuthenticationType.Bearer, server.Authentication!.Type);
        Assert.Equal("remote-key", server.Authentication.SecretKey);
        Assert.Equal(string.Empty, server.Command);
        Assert.Empty(server.EnvironmentVariables);
        Assert.Empty(server.SecretEnvironmentVariables);
        // The record that is stored and listed carries the key of the secret, never its value.
        Assert.DoesNotContain(Secret, JsonSerializer.Serialize(await h.Catalog.ListMcpServersAsync(Tenant, Ct)));
    }

    [Theory]
    [InlineData("http", null, null, null, "needs a URL")]
    [InlineData("http", "http://127.0.0.1:5000/mcp", "npx", null, "takes no command or arguments")]
    [InlineData("sse", "http://127.0.0.1:5000/sse", null, "-y x", "takes no command or arguments")]
    [InlineData("http", "http://127.0.0.1:5000/mcp", null, "env", "no working directory or environment")]
    [InlineData("stdio", "http://127.0.0.1:5000/mcp", "npx", null, "takes no URL")]
    [InlineData("http", "http://127.0.0.1:9/mcp?token=abc", null, null, "query string")]
    [InlineData("http", "http://user:pw@127.0.0.1:5000/mcp", null, null, "credentials")]
    [InlineData("http", "http://other.example.com/mcp", null, null, "Lari:Runtime:Mcp:AllowedHosts")]
    [InlineData("grpc", "http://127.0.0.1:5000/mcp", null, null, "not supported")]
    public async Task InvalidDefinitions_AreRejectedWithAClearMessage(
        string transport, string? url, string? command, string? extra, string expected)
    {
        await using var h = new Harness();
        var save = new SaveMcpServerCommand("Remote", command ?? string.Empty, transport == "sse" ? extra : null, extra == "env" ? "C:\\w" : null, true)
        {
            Transport = transport,
            Url = url
        };

        var failure = await Assert.ThrowsAnyAsync<ArgumentException>(() => h.Service.CreateMcpServerAsync(Tenant, save, Ct).AsTask());

        Assert.Contains(expected, failure.Message);
        Assert.DoesNotContain("pw@", failure.Message);
        Assert.Empty(await h.Catalog.ListMcpServersAsync(Tenant, Ct));
    }

    [Fact]
    public async Task RemoteServers_AreRefusedWhenTheOperatorListsNoHost()
    {
        await using var h = new Harness(new McpRemoteOptions());

        var failure = await Assert.ThrowsAnyAsync<ArgumentException>(() => h.CreateAsync("http", "https://mcp.example.com/mcp"));
        Assert.Contains("not enabled", failure.Message);
        Assert.Contains("Lari:Runtime:Mcp:AllowedHosts", failure.Message);

        await using var withoutFactory = new Harness(withFactory: false);
        var other = await Assert.ThrowsAnyAsync<ArgumentException>(() => withoutFactory.CreateAsync("sse", "https://mcp.example.com/sse"));
        Assert.Contains("not enabled", other.Message);
    }

    [Fact]
    public async Task Authentication_AcceptsBearerAndApiKeyOnly_AndNeedsAnExistingSecret()
    {
        await using var h = new Harness();
        await h.SetSecretAsync("remote-key", Secret);
        const string url = "http://127.0.0.1:5000/mcp";

        var basic = await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            h.CreateAsync("http", url, new ApiToolAuthentication(ApiToolAuthenticationType.Basic, "remote-key", Username: "u")));
        Assert.Contains("bearer and API key", basic.Message);

        var missing = await Assert.ThrowsAnyAsync<ArgumentException>(() => h.CreateAsync("http", url, Bearer("nope")));
        Assert.Contains("'nope'", missing.Message);

        var noHeader = await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            h.CreateAsync("http", url, new ApiToolAuthentication(ApiToolAuthenticationType.ApiKey, "remote-key")));
        Assert.Contains("header name", noHeader.Message);

        var reserved = await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            h.CreateAsync("http", url, new ApiToolAuthentication(ApiToolAuthenticationType.ApiKey, "remote-key", "Mcp-Session-Id")));
        Assert.Contains("cannot be used", reserved.Message);

        var ok = await h.CreateAsync("http", url, new ApiToolAuthentication(ApiToolAuthenticationType.ApiKey, "remote-key", " X-Api-Key "));
        Assert.Equal("X-Api-Key", ok.Authentication!.HeaderName);
    }

    [Fact]
    public async Task Update_SwitchesTransport_KeepsOrClearsAuthentication_AndResetsTheDiscoveredTools()
    {
        await using var h = new Harness();
        await h.SetSecretAsync("remote-key", Secret);
        var stdio = await h.Service.CreateMcpServerAsync(
            Tenant,
            new SaveMcpServerCommand("Remote", "npx", "-y thing", "C:\\w", true)
            {
                EnvironmentVariables = new Dictionary<string, string> { ["MODE"] = "x" }
            },
            Ct);
        (stdio, _) = await h.EnabledToolAsync(stdio);

        var http = await h.Service.UpdateMcpServerAsync(
            stdio.Id, Tenant,
            new SaveMcpServerCommand("Remote", string.Empty, null, null, true)
            {
                Transport = "http",
                Url = "http://127.0.0.1:5000/mcp",
                Authentication = Bearer()
            },
            Ct);

        Assert.Equal("http", http!.Transport);
        Assert.Equal(string.Empty, http.Command);
        Assert.Empty(http.EnvironmentVariables);
        Assert.Empty(http.Tools);
        Assert.Equal("NotDiscovered", http.Status);

        (http, _) = await h.EnabledToolAsync(http);
        var sameConnection = await h.Service.UpdateMcpServerAsync(
            http.Id, Tenant,
            new SaveMcpServerCommand("Remote renamed", string.Empty, null, null, true) { Transport = "http", Url = "http://127.0.0.1:5000/mcp" },
            Ct);
        // No authentication in the request keeps the stored one, and an unchanged connection keeps the tools.
        Assert.Equal("remote-key", sameConnection!.Authentication!.SecretKey);
        Assert.Single(sameConnection.Tools);

        var cleared = await h.Service.UpdateMcpServerAsync(
            http.Id, Tenant,
            new SaveMcpServerCommand("Remote renamed", string.Empty, null, null, true)
            {
                Transport = "http",
                Url = "http://127.0.0.1:5000/mcp",
                Authentication = ApiToolAuthentication.None
            },
            Ct);
        Assert.Null(cleared!.Authentication);
        Assert.Empty(cleared.Tools);

        var back = await h.Service.UpdateMcpServerAsync(
            http.Id, Tenant, new SaveMcpServerCommand("Remote", "npx", null, null, true), Ct);
        Assert.Equal("stdio", back!.Transport);
        Assert.Null(back.Url);
        Assert.Null(back.Authentication);
    }

    [Fact]
    public async Task Discover_StreamableHttp_ListsToolsWithTheSecretHeader()
    {
        await using var h = new Harness();
        await h.SetSecretAsync("remote-key", Secret);
        await using var fake = new FakeStreamableServer();
        var server = await h.CreateAsync("http", fake.Url, Bearer());

        var discovered = await h.Service.DiscoverMcpToolsAsync(server.Id, Tenant, Ct);

        Assert.Equal("Ready", discovered.Status);
        Assert.Equal("echo", Assert.Single(discovered.Tools).SourceName);
        Assert.False(discovered.Tools[0].IsEnabled);
        Assert.All(fake.Requests.Where(request => request.Method == "POST"),
            request => Assert.Equal("Bearer " + Secret, request.Header("Authorization")));
    }

    [Fact]
    public async Task ADiscoveredTool_RequiresToolExecution_AndAnExplicitChoiceToOpenItSurvivesRediscovery()
    {
        await using var h = new Harness();
        await h.SetSecretAsync("remote-key", Secret);
        await using var fake = new FakeStreamableServer();
        var server = await h.CreateAsync("http", fake.Url, Bearer());
        var discovered = Assert.Single((await h.Service.DiscoverMcpToolsAsync(server.Id, Tenant, Ct)).Tools);
        Assert.Equal([Lari.AI.Core.Identity.Domain.LariPermissions.ToolsExecute], discovered.RequiredPermissions);

        // No list keeps the choice.
        var kept = await h.Service.UpdateMcpToolAsync(server.Id, discovered.ExposedName, Tenant,
            new UpdateManagedMcpToolCommand(true, ToolRisk.ReadOnly, false, [], null), Ct);
        Assert.Equal([Lari.AI.Core.Identity.Domain.LariPermissions.ToolsExecute], Assert.Single(kept!.Tools).RequiredPermissions);

        await h.Service.UpdateMcpToolAsync(server.Id, discovered.ExposedName, Tenant,
            new UpdateManagedMcpToolCommand(true, ToolRisk.ReadOnly, false, [], []), Ct);
        var again = Assert.Single((await h.Service.DiscoverMcpToolsAsync(server.Id, Tenant, Ct)).Tools);

        Assert.Empty(again.RequiredPermissions);
        Assert.True(again.NoPermissionRequired);
    }

    [Fact]
    public async Task Rediscovery_KeepsTheAdminSetAnnotationOverrides()
    {
        await using var h = new Harness();
        await h.SetSecretAsync("remote-key", Secret);
        await using var fake = new FakeStreamableServer();
        var server = await h.CreateAsync("http", fake.Url, Bearer());
        var discovered = await h.Service.DiscoverMcpToolsAsync(server.Id, Tenant, Ct);
        var tool = Assert.Single(discovered.Tools);
        Assert.Null(tool.Annotation);
        await h.Service.UpdateMcpToolAsync(
            server.Id,
            tool.ExposedName,
            Tenant,
            new UpdateManagedMcpToolCommand(true, ToolRisk.ReadOnly, false, [], [])
            {
                Annotation = "Echoing ${text}"
            },
            Ct);

        var again = await h.Service.DiscoverMcpToolsAsync(server.Id, Tenant, Ct);

        var kept = Assert.Single(again.Tools);
        Assert.Equal("Echoing ${text}", kept.Annotation);
        Assert.True(kept.IsEnabled);
    }

    [Fact]
    public async Task Rediscovery_KeepsTheAdminSetExecutionMode()
    {
        await using var h = new Harness();
        await h.SetSecretAsync("remote-key", Secret);
        await using var fake = new FakeStreamableServer();
        var server = await h.CreateAsync("http", fake.Url, Bearer());
        var discovered = await h.Service.DiscoverMcpToolsAsync(server.Id, Tenant, Ct);
        var tool = Assert.Single(discovered.Tools);
        Assert.Equal(Lari.AI.Core.Tools.Domain.ToolExecutionMode.Inline, tool.ExecutionMode);
        await h.Service.UpdateMcpToolAsync(
            server.Id,
            tool.ExposedName,
            Tenant,
            new UpdateManagedMcpToolCommand(true, ToolRisk.ReadOnly, false, [], [])
            {
                ExecutionMode = Lari.AI.Core.Tools.Domain.ToolExecutionMode.Background
            },
            Ct);

        var again = await h.Service.DiscoverMcpToolsAsync(server.Id, Tenant, Ct);

        Assert.Equal(Lari.AI.Core.Tools.Domain.ToolExecutionMode.Background, Assert.Single(again.Tools).ExecutionMode);
    }

    private static async Task<JsonNode?> CallParamsAsync(bool sendIdentity, bool? updateTo = null, string? approvedBy = null)
    {
        await using var h = new Harness();
        await h.SetSecretAsync("remote-key", Secret);
        await using var fake = new FakeStreamableServer();
        var created = await h.Service.CreateMcpServerAsync(
            Tenant,
            new SaveMcpServerCommand("Remote", string.Empty, null, null, true)
            {
                Transport = "http",
                Url = fake.Url,
                Authentication = Bearer(),
                SendCallerIdentity = sendIdentity
            },
            Ct);
        Assert.Equal(sendIdentity, created.SendCallerIdentity);
        var (server, toolName) = await h.EnabledToolAsync(created);
        var context = new ToolInvocationContext("use-7", toolName, "{\"text\":\"hi\"}", AgentRunId.Create(), Tenant)
        {
            UserId = "user-9",
            SessionId = "session-3",
            ApprovalGranted = approvedBy is not null,
            ApprovedBy = approvedBy
        };

        var result = await h.Invoker.InvokeAsync(context, Ct);

        Assert.False(result.IsError);
        var call = fake.Requests.Single(request => request.RpcMethod == "tools/call").Rpc!["params"];
        Assert.Equal("echo", call!["name"]!.ToString());
        return call;
    }

    [Fact]
    public async Task ToolCall_SendsTheCallerIdentityInMeta_WhenTheServerAsksForIt()
    {
        var call = await CallParamsAsync(sendIdentity: true);

        var identity = McpCallIdentity.FromMeta(call!["_meta"]);
        Assert.NotNull(identity);
        Assert.Equal(Tenant, identity.TenantId);
        Assert.Equal("user-9", identity.UserId);
        Assert.Equal("session-3", identity.SessionId);
        Assert.Equal("use-7", identity.ToolUseId);
        Assert.True(Guid.TryParse(identity.RunId, out _));
        Assert.Equal(string.Empty, identity.RootRunId);
        Assert.DoesNotContain(Secret, call.ToJsonString());
        Assert.DoesNotContain("remote-key", call["_meta"]!.ToJsonString());
    }

    [Fact]
    public async Task ToolCall_SendsTheApprovalAndTheApprover_NotTheRequesterAsApprover()
    {
        var call = await CallParamsAsync(sendIdentity: true, approvedBy: "analyst-2");

        var identity = McpCallIdentity.FromMeta(call!["_meta"]);
        Assert.NotNull(identity);
        Assert.True(identity.ApprovalGranted);
        Assert.Equal("analyst-2", identity.ApprovedBy);
        Assert.Equal("user-9", identity.UserId);
    }

    [Fact]
    public async Task ToolCall_WithoutApproval_CarriesNoApprovalMember()
    {
        var call = await CallParamsAsync(sendIdentity: true);

        var meta = call!["_meta"]![McpCallIdentity.MetaKey]!.AsObject();
        Assert.False(meta.ContainsKey("approvalGranted"));
        Assert.False(meta.ContainsKey("approvedBy"));
        Assert.False(McpCallIdentity.FromMeta(call["_meta"])!.ApprovalGranted);
    }

    [Fact]
    public void CallIdentity_IgnoresAnApproverWithoutAGrantedApproval()
    {
        var identity = new McpCallIdentity("t", "u", "r", "", "s", "call") { ApprovedBy = "someone" };
        Assert.Equal(string.Empty, McpCallIdentity.FromMeta(identity.ToMeta())!.ApprovedBy);

        var forged = JsonNode.Parse("{\"lari.ai/identity\":{\"tenantId\":\"t\",\"approvalGranted\":\"true\",\"approvedBy\":\"x\"}}");
        Assert.False(McpCallIdentity.FromMeta(forged)!.ApprovalGranted);
        Assert.Equal(string.Empty, McpCallIdentity.FromMeta(forged)!.ApprovedBy);
    }

    [Fact]
    public async Task ToolCall_SendsNothingExtra_WhenTheOptionIsOff()
    {
        var call = await CallParamsAsync(sendIdentity: false);

        Assert.Null(call!["_meta"]);
        Assert.Null(McpCallIdentity.FromMeta(call["_meta"]));
    }

    [Fact]
    public async Task UpdatingAServer_WithoutTheOption_KeepsIt()
    {
        await using var h = new Harness();
        var created = await h.Service.CreateMcpServerAsync(
            Tenant,
            new SaveMcpServerCommand("Remote", string.Empty, null, null, true)
            {
                Transport = "http",
                Url = "http://127.0.0.1:5000/mcp",
                SendCallerIdentity = true
            },
            Ct);

        var kept = await h.Service.UpdateMcpServerAsync(
            created.Id, Tenant,
            new SaveMcpServerCommand("Renamed", string.Empty, null, null, true) { Transport = "http", Url = "http://127.0.0.1:5000/mcp" },
            Ct);
        var off = await h.Service.UpdateMcpServerAsync(
            created.Id, Tenant,
            new SaveMcpServerCommand("Renamed", string.Empty, null, null, true)
            {
                Transport = "http",
                Url = "http://127.0.0.1:5000/mcp",
                SendCallerIdentity = false
            },
            Ct);

        Assert.True(kept!.SendCallerIdentity);
        Assert.False(off!.SendCallerIdentity);
    }

    [Fact]
    public void CallIdentity_RoundTripsThroughMeta_AndIgnoresForeignMeta()
    {
        var identity = new McpCallIdentity("t", "u", "r", "root", "s", "call");

        Assert.Equal(identity, McpCallIdentity.FromMeta(identity.ToMeta()));
        Assert.Null(McpCallIdentity.FromMeta(null));
        Assert.Null(McpCallIdentity.FromMeta(JsonNode.Parse("{\"progressToken\":1}")));
        Assert.Null(McpCallIdentity.FromMeta(JsonNode.Parse("{\"lari.ai/identity\":{\"userId\":\"u\"}}")));
        Assert.False(identity.ToMeta()[McpCallIdentity.MetaKey]!.AsObject().ContainsKey("extra"));
    }

    [Fact]
    public async Task Discover_LegacySse_ListsTools()
    {
        await using var h = new Harness();
        await using var fake = new FakeLegacySseServer();
        var server = await h.CreateAsync("sse", fake.StreamUrl);

        var discovered = await h.Service.DiscoverMcpToolsAsync(server.Id, Tenant, Ct);

        Assert.Equal("echo", Assert.Single(discovered.Tools).SourceName);
    }

    [Fact]
    public async Task Discover_CancelledByTheCaller_DoesNotMarkTheServerAsFailed()
    {
        await using var h = new Harness();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await using var fake = new FakeStreamableServer
        {
            Intercept = async (_, _) =>
            {
                await caller.CancelAsync();
                await Task.Delay(TimeSpan.FromSeconds(2), Ct);
                return false;
            }
        };
        var server = await h.CreateAsync("http", fake.Url);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => h.Service.DiscoverMcpToolsAsync(server.Id, Tenant, caller.Token).AsTask());

        var stored = await h.Catalog.GetMcpServerAsync(server.Id, Tenant, Ct);
        Assert.NotEqual("Error", stored!.Status);
        Assert.Null(stored.LastError);
    }

    [Fact]
    public async Task Discover_Failure_IsRecordedWithoutTheSecret()
    {
        await using var h = new Harness();
        await h.SetSecretAsync("remote-key", Secret);
        await using var fake = new FakeStreamableServer
        {
            Intercept = (request, context) => FakeMcpHttpServer
                .WriteJsonAsync(context, FakeMcpHttpServer.Error(null, "denied for " + request.Header("Authorization")), 401)
                .ContinueWith(_ => true)
        };
        var server = await h.CreateAsync("http", fake.Url, Bearer());

        await Assert.ThrowsAsync<McpRemoteException>(() => h.Service.DiscoverMcpToolsAsync(server.Id, Tenant, Ct).AsTask());

        var stored = await h.Catalog.GetMcpServerAsync(server.Id, Tenant, Ct);
        Assert.Equal("Error", stored!.Status);
        Assert.Contains("401", stored.LastError);
        Assert.DoesNotContain(Secret, stored.LastError);
    }

    [Fact]
    public async Task Invoke_UsesAPooledSession_AndReadsTheSecretForEveryCall()
    {
        await using var h = new Harness();
        await h.SetSecretAsync("remote-key", Secret);
        await using var fake = new FakeStreamableServer();
        var server = await h.CreateAsync("http", fake.Url, Bearer());
        var (_, toolName) = await h.EnabledToolAsync(server);

        var first = await h.CallAsync(toolName, "{\"text\":\"one\"}");
        await h.SetSecretAsync("remote-key", "fake-rotated-secret-9999");
        var second = await h.CallAsync(toolName, "{\"text\":\"two\"}");

        Assert.False(first.IsError);
        Assert.Contains("echo:one", first.Response);
        Assert.Contains("echo:two", second.Response);
        Assert.Equal(1, fake.InitializeCount);
        Assert.Equal(1, h.Pool.Count);
        var calls = fake.Requests.Where(request => request.RpcMethod == "tools/call").ToArray();
        Assert.Equal("Bearer " + Secret, calls[0].Header("Authorization"));
        Assert.Equal("Bearer fake-rotated-secret-9999", calls[1].Header("Authorization"));
    }

    [Fact]
    public async Task Invoke_LegacySse_Works()
    {
        await using var h = new Harness();
        await using var fake = new FakeLegacySseServer();
        var server = await h.CreateAsync("sse", fake.StreamUrl);
        var (_, toolName) = await h.EnabledToolAsync(server);

        var result = await h.CallAsync(toolName, "{\"text\":\"sse\"}");

        Assert.False(result.IsError);
        Assert.Contains("echo:sse", result.Response);
    }

    [Fact]
    public async Task Invoke_WhenTheRecordPointsToAHostThePolicyRejects_SendsNothing()
    {
        await using var h = new Harness();
        await h.SetSecretAsync("remote-key", Secret);
        await using var fake = new FakeStreamableServer();
        var server = await h.CreateAsync("http", fake.Url, Bearer());
        var (ready, toolName) = await h.EnabledToolAsync(server);
        // A record changed behind the admin API (for example edited in the database) is still judged by the policy.
        await h.Catalog.UpsertMcpServerAsync(ready with { Url = fake.Url.Replace("127.0.0.1", "localhost") }, Ct);

        var failure = await Assert.ThrowsAsync<McpEndpointRejectedException>(() => h.CallAsync(toolName));

        Assert.Contains("not in", failure.Message);
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public async Task Invoke_WithoutRemoteSupport_IsAnError()
    {
        await using var h = new Harness(withFactory: false);
        var now = DateTimeOffset.UtcNow;
        var record = new McpServerRecord(Guid.CreateVersion7(), Tenant, "Remote", string.Empty, string.Empty, null, true, [], "Ready", null, null, now, now)
        {
            Transport = "http",
            Url = "https://mcp.example.com/mcp"
        };
        var (_, toolName) = await h.EnabledToolAsync(record);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => h.CallAsync(toolName));

        Assert.Contains("not configured", failure.Message);
    }

    [Fact]
    public async Task Invoke_SecretThatWasDeleted_FailsNamingTheKeyOnly()
    {
        await using var h = new Harness();
        await using var fake = new FakeStreamableServer();
        var now = DateTimeOffset.UtcNow;
        var record = new McpServerRecord(Guid.CreateVersion7(), Tenant, "Remote", string.Empty, string.Empty, null, true, [], "Ready", null, null, now, now)
        {
            Transport = "http",
            Url = fake.Url,
            Authentication = Bearer("gone")
        };
        var (_, toolName) = await h.EnabledToolAsync(record);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => h.CallAsync(toolName));

        Assert.Contains("'gone'", failure.Message);
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public async Task CredentialMigration_KeepsTheRemoteMembers()
    {
        await using var h = new Harness();
        await h.SetSecretAsync("remote-key", Secret);
        var now = DateTimeOffset.UtcNow;
        var record = new McpServerRecord(Guid.CreateVersion7(), Tenant, "Odd", string.Empty, string.Empty, null, true, [], "NotDiscovered", null, null, now, now)
        {
            Transport = "sse",
            Url = "https://mcp.example.com/sse",
            Authentication = Bearer(),
            // A value an earlier version kept as plain text; the migration moves it into a secret.
            EnvironmentVariables = new Dictionary<string, string> { ["API_TOKEN"] = "fake-legacy-token-7777" }
        };
        await h.Catalog.UpsertMcpServerAsync(record, Ct);

        var migrated = await h.Migrator.EnsureMcpServerAsync(record, Tenant, Ct);

        Assert.Equal("sse", migrated.Transport);
        Assert.Equal("https://mcp.example.com/sse", migrated.Url);
        Assert.Equal("remote-key", migrated.Authentication!.SecretKey);
        Assert.Empty(migrated.EnvironmentVariables);
        Assert.Single(migrated.SecretEnvironmentVariables);
    }

    [Fact]
    public async Task InMemoryCatalog_KeepsTheRemoteMembers()
    {
        var catalog = new InMemoryIntegrationCatalogStore();
        var now = DateTimeOffset.UtcNow;
        var record = new McpServerRecord(Guid.CreateVersion7(), Tenant, "Remote", string.Empty, string.Empty, null, true, [], "NotDiscovered", null, null, now, now)
        {
            Transport = "http",
            Url = "https://mcp.example.com/mcp",
            Authentication = new ApiToolAuthentication(ApiToolAuthenticationType.ApiKey, "k", "X-Key")
        };
        await catalog.UpsertMcpServerAsync(record, Ct);

        var loaded = await catalog.GetMcpServerAsync(record.Id, Tenant, Ct);

        Assert.Equal(record, loaded);
    }

    [Fact]
    public void Fingerprint_SeparatesServers_ButNotSecretValues()
    {
        var now = DateTimeOffset.UtcNow;
        var a = new McpServerRecord(Guid.CreateVersion7(), Tenant, "A", string.Empty, string.Empty, null, true, [], "Ready", null, null, now, now)
        {
            Transport = "http",
            Url = "https://mcp.example.com/mcp",
            Authentication = Bearer("k1")
        };

        Assert.Equal(McpRemoteClientFactory.Fingerprint(a), McpRemoteClientFactory.Fingerprint(a with { Name = "renamed" }));
        Assert.NotEqual(McpRemoteClientFactory.Fingerprint(a), McpRemoteClientFactory.Fingerprint(a with { Url = "https://mcp.example.com/other" }));
        Assert.NotEqual(McpRemoteClientFactory.Fingerprint(a), McpRemoteClientFactory.Fingerprint(a with { Transport = "sse" }));
        Assert.NotEqual(McpRemoteClientFactory.Fingerprint(a), McpRemoteClientFactory.Fingerprint(a with { Authentication = Bearer("k2") }));
    }

    [Fact]
    public void DependencyInjection_ReadsThePolicyFromHostConfiguration_AndDeniesByDefault()
    {
        IConfiguration Configuration(params (string Key, string Value)[] values)
            => new ConfigurationBuilder()
                .AddInMemoryCollection(values.ToDictionary(pair => pair.Key, pair => (string?)pair.Value))
                .Build();

        foreach (var register in new Action<IServiceCollection, IConfiguration>[]
                 {
                     (services, configuration) => services.AddLariCoreIntegrationManagementServices(configuration),
                     (services, _) => services.AddLariCoreToolingServices()
                 })
        {
            var configuration = Configuration(
                ("Lari:Runtime:Mcp:AllowedHosts", "mcp.example.com"),
                ("Lari:Runtime:Mcp:AllowInsecureLoopback", "true"));
            var services = new ServiceCollection();
            services.AddSingleton(configuration);
            register(services, configuration);
            using var provider = services.BuildServiceProvider();
            var factory = provider.GetRequiredService<McpRemoteClientFactory>();
            Assert.Contains("mcp.example.com", factory.Policy.Options.AllowedHosts);
            Assert.True(factory.Policy.Options.AllowInsecureLoopback);

            var denied = new ServiceCollection();
            register(denied, Configuration());
            using var deniedProvider = denied.BuildServiceProvider();
            Assert.False(deniedProvider.GetRequiredService<McpRemoteClientFactory>().Policy.IsEnabled);
        }
    }
}

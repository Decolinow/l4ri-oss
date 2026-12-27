using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>
/// The MCP and A2A endpoints through the real host: off by default, personal access token only, tenant and user isolation, and an
/// approval-required tool that does not run until a person approves it.
/// </summary>
public sealed class CoreApiAgentProtocolsJourneyTests
{
    private const string ToolName = "agent_protocol_probe";
    private const string AgentName = "protocol-agent";
    private const string FinalText = "Protocol run finished.";
    private const string Mcp = "/api/lari/mcp";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task BothEndpoints_AreAbsentByDefault()
    {
        await using var world = await World.CreateAsync(enabled: false);

        using var mcp = await SendLegacyAsync(world.Token, "tools/list");
        using var card = await world.Token.GetAsync($"/api/lari/a2a/agents/{world.AgentId}/.well-known/agent-card.json", Ct);

        Assert.Equal(HttpStatusCode.NotFound, mcp.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, card.StatusCode);
    }

    [Fact]
    public async Task Calls_NeedAPersonalToken_AndAnAllowedOrigin()
    {
        await using var world = await World.CreateAsync();

        using var anonymousClient = world.CreateClient(null);
        using var anonymous = await SendLegacyAsync(anonymousClient, "tools/list");
        using var session = await SendLegacyAsync(world.Admin, "tools/list");
        using var foreignOrigin = new HttpRequestMessage(HttpMethod.Post, Mcp)
        {
            Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method = "tools/list" })
        };
        foreignOrigin.Headers.Add("Origin", "http://attacker.example");
        using var refusedOrigin = await world.Token.SendAsync(foreignOrigin, Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, session.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, refusedOrigin.StatusCode);
    }

    [Fact]
    public async Task Mcp_ServesBothProtocolEras()
    {
        await using var world = await World.CreateAsync();

        using var initialize = await SendLegacyAsync(world.Token, "initialize", new { protocolVersion = "2025-06-18", capabilities = new { } });
        var initialized = await ReadAsync(initialize);
        Assert.Equal("2025-06-18", initialized.GetProperty("result").GetProperty("protocolVersion").GetString());

        var listed = await ReadAsync(await SendLegacyAsync(world.Token, "tools/list"));
        var names = listed.GetProperty("result").GetProperty("tools").EnumerateArray()
            .Select(tool => tool.GetProperty("name").GetString()).ToList();
        Assert.Contains("agent_" + AgentName, names);
        Assert.Contains("get_run", names);

        using var discover = await SendModernAsync(world.Token, "server/discover", headerMethod: "server/discover");
        var discovered = await ReadAsync(discover);
        Assert.Equal("complete", discovered.GetProperty("result").GetProperty("resultType").GetString());

        using var mismatch = await SendModernAsync(world.Token, "tools/list", headerMethod: "tools/call");
        Assert.Equal(HttpStatusCode.BadRequest, mismatch.StatusCode);
        Assert.Equal(-32020, (await ReadAsync(mismatch)).GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task Mcp_ApprovalRequiredTool_DoesNotRun_AndARejectionRunsNothing()
    {
        await using var world = await World.CreateAsync();

        var called = await ReadAsync(await SendLegacyAsync(
            world.Token, "tools/call", new { name = "agent_" + AgentName, arguments = new { message = "use the tool" } }));

        var structured = called.GetProperty("result").GetProperty("structuredContent");
        Assert.Equal("awaiting_approval", structured.GetProperty("status").GetString());
        Assert.EndsWith("/approvals", structured.GetProperty("approvalUrl").GetString(), StringComparison.Ordinal);
        Assert.Equal(0, world.Tools.Calls);
        var runId = structured.GetProperty("runId").GetString()!;

        var pending = await world.Admin.GetFromJsonAsync<JsonElement>("/api/lari/approvals/pending", Ct);
        var callId = pending.GetProperty("items").EnumerateArray().Single().GetProperty("toolCallId").GetString()!;
        using var reject = await world.Admin.PostAsync(
            $"/api/lari/runs/{runId}/approvals/{Uri.EscapeDataString(callId)}/reject", null, Ct);
        Assert.Equal(HttpStatusCode.OK, reject.StatusCode);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        while (true)
        {
            var read = await ReadAsync(await SendLegacyAsync(world.Token, "tools/call", new { name = "get_run", arguments = new { runId } }));
            var result = read.GetProperty("result");
            if (result.GetProperty("structuredContent").GetProperty("status").GetString() == "completed"
                && result.GetProperty("content")[0].GetProperty("text").GetString() == FinalText)
            {
                break;
            }

            await Task.Delay(100, timeout.Token);
        }

        Assert.Equal(0, world.Tools.Calls);
    }

    [Fact]
    public async Task Runs_AreNotVisibleToAnotherTenant()
    {
        await using var world = await World.CreateAsync();
        var called = await ReadAsync(await SendLegacyAsync(
            world.Token, "tools/call", new { name = "agent_" + AgentName, arguments = new { message = "use the tool" } }));
        var runId = called.GetProperty("result").GetProperty("structuredContent").GetProperty("runId").GetString()!;

        using var foreign = await world.OtherTenantTokenAsync();
        var listed = await ReadAsync(await SendLegacyAsync(foreign, "tools/list"));
        var read = await ReadAsync(await SendLegacyAsync(foreign, "tools/call", new { name = "get_run", arguments = new { runId } }));
        var direct = await ReadAsync(await SendLegacyAsync(
            foreign, "tools/call", new { name = "agent_" + AgentName, arguments = new { message = "hello" } }));
        using var card = await foreign.GetAsync($"/api/lari/a2a/agents/{world.AgentId}/.well-known/agent-card.json", Ct);

        Assert.DoesNotContain(listed.GetProperty("result").GetProperty("tools").EnumerateArray(),
            tool => tool.GetProperty("name").GetString() == "agent_" + AgentName);
        Assert.True(read.GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.Equal(-32602, direct.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(HttpStatusCode.NotFound, card.StatusCode);
    }

    [Fact]
    public async Task A2A_ApprovalPause_IsAuthRequired_AndCancelRunsNothing()
    {
        await using var world = await World.CreateAsync();
        var url = $"/api/lari/a2a/agents/{world.AgentId}";

        var card = await world.Token.GetFromJsonAsync<JsonElement>(url + "/.well-known/agent-card.json", Ct);
        Assert.Equal("1.0", card.GetProperty("supportedInterfaces")[0].GetProperty("protocolVersion").GetString());

        var message = new { messageId = "m1", role = "ROLE_USER", parts = new[] { new { text = "use the tool" } } };
        var noVersion = await ReadAsync(await SendA2AAsync(world.Token, url, "SendMessage", new { message }, version: null));
        Assert.Equal(-32009, noVersion.GetProperty("error").GetProperty("code").GetInt32());

        var sent = await ReadAsync(await SendA2AAsync(world.Token, url, "SendMessage", new { message }));
        var task = sent.GetProperty("result").GetProperty("task");
        Assert.Equal("TASK_STATE_AUTH_REQUIRED", task.GetProperty("status").GetProperty("state").GetString());
        var taskId = task.GetProperty("id").GetString();

        var cancelled = await ReadAsync(await SendA2AAsync(world.Token, url, "CancelTask", new { id = taskId }));
        Assert.Equal("TASK_STATE_CANCELED", cancelled.GetProperty("result").GetProperty("status").GetProperty("state").GetString());
        var again = await ReadAsync(await SendA2AAsync(world.Token, url, "CancelTask", new { id = taskId }));
        Assert.Equal(-32002, again.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(0, world.Tools.Calls);
    }

    [Fact]
    public async Task A2A_AContextContinuesTheConversation_AndItsTasksAreListed()
    {
        await using var world = await World.CreateAsync();
        var url = $"/api/lari/a2a/agents/{world.AgentId}";

        var first = (await ReadAsync(await SendA2AAsync(world.Token, url, "SendMessage", new { message = Message("just answer: first") })))
            .GetProperty("result").GetProperty("task");
        var contextId = first.GetProperty("contextId").GetString();
        var second = (await ReadAsync(await SendA2AAsync(
                world.Token, url, "SendMessage", new { message = Message("just answer: second", contextId) })))
            .GetProperty("result").GetProperty("task");

        Assert.Equal("TASK_STATE_COMPLETED", second.GetProperty("status").GetProperty("state").GetString());
        Assert.Equal(contextId, second.GetProperty("contextId").GetString());
        Assert.Contains(world.Chat.LastUserMessages, text => text.Contains("just answer: first", StringComparison.Ordinal));

        var unknown = await ReadAsync(await SendA2AAsync(
            world.Token, url, "SendMessage", new { message = Message("just answer", Guid.NewGuid().ToString()) }));
        Assert.Equal(-32602, unknown.GetProperty("error").GetProperty("code").GetInt32());
        var toTask = await ReadAsync(await SendA2AAsync(world.Token, url, "SendMessage", new
        {
            message = new { messageId = "m", role = "ROLE_USER", taskId = first.GetProperty("id").GetString(), parts = new[] { new { text = "more" } } }
        }));
        Assert.Equal(-32004, toTask.GetProperty("error").GetProperty("code").GetInt32());

        var page = (await ReadAsync(await SendA2AAsync(world.Token, url, "ListTasks", new { contextId, pageSize = 1 })))
            .GetProperty("result");
        Assert.Equal(2, page.GetProperty("totalSize").GetInt32());
        var newest = Assert.Single(page.GetProperty("tasks").EnumerateArray());
        Assert.Equal(second.GetProperty("id").GetString(), newest.GetProperty("id").GetString());
        Assert.False(newest.TryGetProperty("artifacts", out _));

        var next = (await ReadAsync(await SendA2AAsync(
                world.Token, url, "ListTasks",
                new { contextId, pageSize = 1, pageToken = page.GetProperty("nextPageToken").GetString(), includeArtifacts = true })))
            .GetProperty("result");
        Assert.Equal(string.Empty, next.GetProperty("nextPageToken").GetString());
        Assert.Equal(
            FinalText,
            next.GetProperty("tasks")[0].GetProperty("artifacts")[0].GetProperty("parts")[0].GetProperty("text").GetString());

        var tooLarge = await ReadAsync(await SendA2AAsync(world.Token, url, "ListTasks", new { pageSize = 101 }));
        Assert.Equal(-32602, tooLarge.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task A2A_Streaming_SendsTheTask_TheAnswer_AndTheFinalState()
    {
        await using var world = await World.CreateAsync();
        var url = $"/api/lari/a2a/agents/{world.AgentId}";

        using var response = await SendA2AAsync(world.Token, url, "SendStreamingMessage", new { message = Message("just answer") });
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        var events = (await response.Content.ReadAsStringAsync(Ct))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(line => line.StartsWith("data: ", StringComparison.Ordinal))
            .Select(line => JsonDocument.Parse(line["data: ".Length..]).RootElement.GetProperty("result"))
            .ToList();

        var taskId = events[0].GetProperty("task").GetProperty("id").GetString();
        var answer = events.Last(item => item.TryGetProperty("artifactUpdate", out _)).GetProperty("artifactUpdate");
        Assert.True(answer.GetProperty("lastChunk").GetBoolean());
        Assert.Equal(FinalText, answer.GetProperty("artifact").GetProperty("parts")[0].GetProperty("text").GetString());
        Assert.Equal(
            "TASK_STATE_COMPLETED",
            events[^1].GetProperty("statusUpdate").GetProperty("status").GetProperty("state").GetString());

        var ended = await ReadAsync(await SendA2AAsync(world.Token, url, "SubscribeToTask", new { id = taskId }));
        Assert.Equal(-32004, ended.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A2A_AnOpenStream_EndsWhenTheTokenIsRevokedOrTheAgentIsDisabled(bool revoke)
    {
        await using var world = await World.CreateAsync();
        var url = $"/api/lari/a2a/agents/{world.AgentId}";
        // A task waiting for an approval keeps its stream open until the stream limit.
        var sent = await ReadAsync(await SendA2AAsync(world.Token, url, "SendMessage", new { message = Message("use the tool") }));
        var taskId = sent.GetProperty("result").GetProperty("task").GetProperty("id").GetString();

        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonContent.Create(new { jsonrpc = "2.0", id = "1", method = "SubscribeToTask", @params = new { id = taskId } })
        };
        request.Headers.Add("A2A-Version", "1.0");
        using var response = await world.Token.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Ct);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        var reading = response.Content.ReadAsStringAsync(Ct);

        if (revoke)
        {
            var tokens = await world.Admin.GetFromJsonAsync<JsonElement>("/api/me/tokens", Ct);
            var items = tokens.ValueKind == JsonValueKind.Array ? tokens : tokens.GetProperty("items");
            using var revoked = await world.Admin.DeleteAsync($"/api/me/tokens/{items[0].GetProperty("id").GetString()}", Ct);
            Assert.True(revoked.IsSuccessStatusCode, revoked.StatusCode.ToString());
        }
        else
        {
            var store = world.Services.GetRequiredService<IAgentRegistry>();
            var agent = await store.GetAsync(new AgentId(world.AgentId), world.TenantId, cancellationToken: Ct);
            await ((IMutableAgentRegistry)store).RegisterAsync(agent! with { IsEnabled = false }, cancellationToken: Ct);
        }

        Assert.Same(reading, await Task.WhenAny(reading, Task.Delay(TimeSpan.FromSeconds(30), Ct)));
        Assert.Equal(0, world.Tools.Calls);
    }

    private static object Message(string text, string? contextId = null)
        => new { messageId = Guid.NewGuid().ToString(), role = "ROLE_USER", contextId, parts = new[] { new { text } } };

    private static Task<HttpResponseMessage> SendLegacyAsync(HttpClient client, string method, object? parameters = null)
        => client.PostAsJsonAsync(Mcp, new { jsonrpc = "2.0", id = 1, method, @params = parameters ?? new { } }, Ct);

    private static Task<HttpResponseMessage> SendModernAsync(HttpClient client, string method, string headerMethod)
    {
        var body = $$$"""
            {"jsonrpc":"2.0","id":1,"method":"{{{method}}}","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{} } } }
            """;
        var request = new HttpRequestMessage(HttpMethod.Post, Mcp) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add("MCP-Protocol-Version", "2026-07-28");
        request.Headers.Add("Mcp-Method", headerMethod);
        return client.SendAsync(request, Ct);
    }

    private static Task<HttpResponseMessage> SendA2AAsync(
        HttpClient client, string url, string method, object parameters, string? version = "1.0")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonContent.Create(new { jsonrpc = "2.0", id = "1", method, @params = parameters })
        };
        if (version is not null) request.Headers.Add("A2A-Version", version);
        return client.SendAsync(request, Ct);
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(Ct);
            using var document = JsonDocument.Parse(text);
            return document.RootElement.Clone();
        }
    }

    private sealed class ProbeTools
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);

        [LariTool(ToolName, Risk = ToolRisk.Write, RequiresApproval = true)]
        public string Probe(string target)
        {
            Interlocked.Increment(ref _calls);
            return "ran " + target;
        }
    }

    private sealed class ProtocolChatClient : IChatClient
    {
        public IReadOnlyList<string> LastUserMessages { get; private set; } = [];

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, FinalText)));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            LastUserMessages = messages.Where(m => m.Role == ChatRole.User).Select(m => m.Text).ToArray();
            var direct = LastUserMessages.LastOrDefault()?.Contains("just answer", StringComparison.Ordinal) == true;
            if (!direct && !messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Any())
            {
                yield return new ChatResponseUpdate(
                    ChatRole.Assistant,
                    [new FunctionCallContent("call-1", ToolName, new Dictionary<string, object?> { ["target"] = "card-1" })]);
                yield break;
            }

            yield return new ChatResponseUpdate(ChatRole.Assistant, FinalText);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class ChatProvider(IChatClient client) : IChatClientProvider
    {
        public IChatClient? GetClient(string? name = null) => client;
        public IReadOnlyList<string> GetRegisteredClientNames() => ["openrouter"];
        public ValueTask<IChatClient?> GetClientAsync(string? name, string? tenantId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IChatClient?>(client);
    }

    private sealed class Factory(bool enabled, ProtocolChatClient chat) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("LARI_ENCRYPTION_KEY", "test-key-with-more-than-thirty-two-characters");
            builder.UseSetting("Agent:WorkingDirectory", Path.Combine(Path.GetTempPath(), "l4ri-agent-protocol-tests"));
            builder.UseSetting("Authentication:TenantBootstrapAllowlist", "default");
            builder.UseSetting("Lari:RateLimiting:Enabled", "false");
            if (enabled)
            {
                builder.UseSetting("Lari:AgentProtocols:Mcp:Enabled", "true");
                builder.UseSetting("Lari:AgentProtocols:A2A:Enabled", "true");
                builder.UseSetting("Lari:AgentProtocols:Agents:0", "*");
            }

            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IChatClientProvider>();
                services.AddSingleton<IChatClientProvider>(new ChatProvider(chat));
            });
        }
    }

    private sealed class World : IAsyncDisposable
    {
        private readonly Factory _factory;

        private World(Factory factory, HttpClient admin, ProbeTools tools)
        {
            _factory = factory;
            Admin = admin;
            Tools = tools;
        }

        /// <summary>The signed-in administrator.</summary>
        public HttpClient Admin { get; }

        /// <summary>The same person through a personal access token limited to running agents.</summary>
        public HttpClient Token { get; private set; } = null!;

        public ProbeTools Tools { get; }
        public IServiceProvider Services => _factory.Services;
        public string TenantId { get; private set; } = string.Empty;
        public ProtocolChatClient Chat { get; private init; } = null!;
        public Guid AgentId { get; private set; }

        public static async Task<World> CreateAsync(bool enabled = true)
        {
            var chat = new ProtocolChatClient();
            var factory = new Factory(enabled, chat);
            var admin = await CoreApiTestTenant.CreateAsync(factory);
            var tools = new ProbeTools();
            await factory.Services.GetRequiredService<InMemoryToolRegistry>().RegisterAsync(tools.GetType(), tools, "agent-protocol-test", Ct);
            await factory.Services.GetRequiredService<IModuleEnablementStore>().UpsertAsync(
                new ModuleEnablementRecord(admin.TenantId, "agent-protocol-test", true, DateTimeOffset.UtcNow, "test"), Ct);
            using (var module = await admin.Client.PutAsJsonAsync("/api/admin/modules/openrouter", new { isEnabled = true }, Ct))
            {
                Assert.Equal(HttpStatusCode.OK, module.StatusCode);
            }

            using var create = await admin.Client.PostAsJsonAsync("/api/admin/agents", new
            {
                name = AgentName,
                description = "Agent protocol journey agent",
                systemPrompt = "You are a deterministic test agent.",
                chatClientName = "openrouter",
                modelId = "openai/gpt-4o-mini",
                temperature = 0.5,
                topP = 1.0,
                topK = 40,
                maxOutputTokens = 512,
                isEnabled = true,
                toolNames = new[] { ToolName },
                knowledgeBases = Array.Empty<string>(),
                tags = new[] { "agent-protocol-test" }
            }, Ct);
            Assert.True(create.StatusCode == HttpStatusCode.Created, await create.Content.ReadAsStringAsync(Ct));
            var created = await create.Content.ReadFromJsonAsync<JsonElement>(Ct);

            var world = new World(factory, admin.Client, tools) { Chat = chat, AgentId = created.GetProperty("id").GetGuid(), TenantId = admin.TenantId };
            world.Token = await world.TokenClientAsync(admin.Client);
            return world;
        }

        public HttpClient CreateClient(string? bearer)
        {
            var client = _factory.CreateClient();
            if (bearer is not null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            return client;
        }

        public async Task<HttpClient> OtherTenantTokenAsync()
        {
            using var tenant = await Admin.PostAsJsonAsync("/api/admin/tenants", new { tenantId = "tenant-b", displayName = "Tenant B" }, Ct);
            Assert.Equal(HttpStatusCode.Created, tenant.StatusCode);
            using var mode = await Admin.PutAsJsonAsync("/api/admin/tenants/mode", new { tenantMode = "MultiTenant" }, Ct);
            Assert.Equal(HttpStatusCode.OK, mode.StatusCode);
            using var switched = await Admin.PostAsJsonAsync("/api/auth/switch-tenant", new { tenantId = "tenant-b" }, Ct);
            Assert.Equal(HttpStatusCode.OK, switched.StatusCode);
            var bearer = (await switched.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("accessToken").GetString();
            using var session = CreateClient(bearer);
            return await TokenClientAsync(session);
        }

        private async Task<HttpClient> TokenClientAsync(HttpClient session)
        {
            using var response = await session.PostAsJsonAsync(
                "/api/me/tokens", new { name = "protocol", permissions = new[] { LariPermissions.RunsExecute } }, Ct);
            Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
            var value = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("value").GetString();
            return CreateClient(value);
        }

        public async ValueTask DisposeAsync()
        {
            Token?.Dispose();
            Admin.Dispose();
            await _factory.DisposeAsync();
        }
    }
}

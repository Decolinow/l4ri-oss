using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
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
/// The approvals inbox end to end: a run pauses on an approval-required tool, the inbox lists it, and a decision made through the very
/// calls the Approvals screen makes (the run-level approve and reject endpoints, the same the chat uses) continues the run in the
/// background exactly as a decision in the chat does. Nothing here subscribes to the run hub, so every journey also shows that a
/// decision needs no open chat tab.
/// </summary>
public sealed class CoreApiApprovalsInboxJourneyTests
{
    private const string Password = "Valid-password-42!";
    private const string ToolName = "approval_inbox_probe";
    private const string PrivilegedToolName = "approval_inbox_privileged_probe";
    private const string ToolOutput = "tool-output-42";
    private const string FinalText = "All done after the decision.";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Approve_RunsTheToolOnce_ReturnsItsResultToTheModel_CompletesTheRun_AndStoresTheReply()
    {
        await using var world = await World.CreateAsync(ToolName);
        var runId = await world.StartAsync(world.Owner, ToolName);
        await world.WaitForStateAsync(runId, AgentRunState.WaitingForApproval);

        // Listed for the administrator and for the owner, not for another member.
        var pendingAdmin = await world.PendingAsync(world.Approver);
        var item = Assert.Single(pendingAdmin, i => i.GetProperty("runId").GetGuid() == runId);
        Assert.Equal(ToolName, item.GetProperty("toolName").GetString());
        Assert.Equal("Write", item.GetProperty("risk").GetString());
        Assert.Equal("tool", item.GetProperty("kind").GetString());
        Assert.Contains("target=card-1", item.GetProperty("argumentsSummary").GetString());
        Assert.Equal(world.OwnerId, item.GetProperty("requestedBy").GetString());
        Assert.True(item.GetProperty("canApprove").GetBoolean());
        Assert.Contains(await world.PendingAsync(world.Owner), i => i.GetProperty("runId").GetGuid() == runId);
        Assert.DoesNotContain(await world.PendingAsync(world.Other), i => i.GetProperty("runId").GetGuid() == runId);

        var callId = item.GetProperty("toolCallId").GetString()!;
        using var approve = await world.Approver.PostAsync(
            $"/api/lari/runs/{runId}/approvals/{Uri.EscapeDataString(callId)}/approve", null, Ct);
        Assert.Equal(HttpStatusCode.OK, approve.StatusCode);

        var run = await world.WaitForTerminalAsync(runId);
        Assert.Equal(AgentRunState.Completed, run.State);
        Assert.Equal(1, world.Tools.Calls);

        // The tool result went back to the model, which then produced the answer.
        Assert.Equal(2, world.Chat.Requests.Count);
        Assert.Contains(world.Chat.Requests[1].SelectMany(m => m.Contents).OfType<FunctionResultContent>(),
            result => result.Result?.ToString()?.Contains(ToolOutput, StringComparison.Ordinal) == true);

        // The reply is stored in the session: it shows when the chat is opened later.
        var history = await world.HistoryAsync(world.Owner, run.SessionId!);
        Assert.Equal(FinalText, history.Last(m => m.GetProperty("role").GetString() == "assistant").GetProperty("content").GetString());

        // Who approved is on the audit trail.
        var audit = await world.Audit.ListAsync("default", null, 100, Ct);
        var entry = Assert.Single(audit, e => e.Action == SecurityAuditAction.ToolApprovalGranted);
        Assert.Equal(world.ApproverId, entry.UserId);
        Assert.Contains(runId.ToString("N"), entry.Detail, StringComparison.Ordinal);

        // The run's event stream carries the pause and then the continuation.
        var events = await world.EventsAsync(runId);
        var types = events.Select(e => e.Type).ToList();
        var paused = types.IndexOf(AgentRunEventType.ApprovalRequested);
        Assert.True(paused >= 0);
        Assert.True(types.IndexOf(AgentRunEventType.ToolCallStarted) > paused);
        Assert.True(types.IndexOf(AgentRunEventType.ToolCallCompleted) > paused);
        Assert.Equal(AgentRunEventType.RunCompleted, types[^1]);

        // No longer pending; recorded in the history with the decider.
        Assert.DoesNotContain(await world.PendingAsync(world.Approver), i => i.GetProperty("runId").GetGuid() == runId);
        var decided = Assert.Single(await world.HistoryItemsAsync(world.Approver), i => i.GetProperty("runId").GetGuid() == runId);
        Assert.Equal("approved", decided.GetProperty("decision").GetString());
        Assert.Equal(world.ApproverId, decided.GetProperty("decidedBy").GetString());
        Assert.Equal(ToolName, decided.GetProperty("toolName").GetString());

        // A second decision is a clear conflict, not a second execution.
        using var again = await world.Approver.PostAsync(
            $"/api/lari/runs/{runId}/approvals/{Uri.EscapeDataString(callId)}/approve", null, Ct);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal(1, world.Tools.Calls);
    }

    [Fact]
    public async Task Reject_GivesTheModelTheRejection_DoesNotRunTheTool_AndCompletesTheRun()
    {
        await using var world = await World.CreateAsync(ToolName);
        var runId = await world.StartAsync(world.Owner, ToolName);
        await world.WaitForStateAsync(runId, AgentRunState.WaitingForApproval);
        var callId = (await world.PendingAsync(world.Approver)).Single(i => i.GetProperty("runId").GetGuid() == runId)
            .GetProperty("toolCallId").GetString()!;

        using var reject = await world.Approver.PostAsync(
            $"/api/lari/runs/{runId}/approvals/{Uri.EscapeDataString(callId)}/reject?reason={Uri.EscapeDataString("wrong card")}", null, Ct);
        Assert.Equal(HttpStatusCode.OK, reject.StatusCode);

        var run = await world.WaitForTerminalAsync(runId);
        Assert.Equal(AgentRunState.Completed, run.State);
        Assert.Equal(0, world.Tools.Calls);
        Assert.Equal(2, world.Chat.Requests.Count);
        var toolResult = Assert.Single(world.Chat.Requests[1].SelectMany(m => m.Contents).OfType<FunctionResultContent>());
        Assert.DoesNotContain(ToolOutput, toolResult.Result?.ToString() ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("wrong card", toolResult.Result?.ToString() ?? string.Empty, StringComparison.Ordinal);

        var history = await world.HistoryAsync(world.Owner, run.SessionId!);
        Assert.Equal(FinalText, history.Last(m => m.GetProperty("role").GetString() == "assistant").GetProperty("content").GetString());

        var decided = Assert.Single(await world.HistoryItemsAsync(world.Approver), i => i.GetProperty("runId").GetGuid() == runId);
        Assert.Equal("rejected", decided.GetProperty("decision").GetString());
        Assert.Equal("wrong card", decided.GetProperty("reason").GetString());
        Assert.Contains(await world.Audit.ListAsync("default", null, 100, Ct),
            e => e.Action == SecurityAuditAction.ToolApprovalRejected && e.UserId == world.ApproverId && e.Detail.Contains("wrong card", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Approve_WithNoChatTabOpen_StillCompletesInTheBackground_AndTheReplyIsThereWhenTheSessionReopens()
    {
        // No hub connection is ever opened in this test: the owner's chat tab is "closed" for the whole journey.
        await using var world = await World.CreateAsync(ToolName);
        var runId = await world.StartAsync(world.Owner, ToolName);
        await world.WaitForStateAsync(runId, AgentRunState.WaitingForApproval);

        // The owner leaves; later an administrator decides from the screen.
        var callId = (await world.PendingAsync(world.Approver)).Single().GetProperty("toolCallId").GetString()!;
        using var approve = await world.Approver.PostAsync($"/api/lari/runs/{runId}/approvals/{Uri.EscapeDataString(callId)}/approve", null, Ct);
        Assert.Equal(HttpStatusCode.OK, approve.StatusCode);
        var run = await world.WaitForTerminalAsync(runId);
        Assert.Equal(AgentRunState.Completed, run.State);

        // The owner comes back, reopens the session and finds the answer.
        var history = await world.HistoryAsync(world.Owner, run.SessionId!);
        Assert.Contains(history, m => m.GetProperty("role").GetString() == "assistant" && m.GetProperty("content").GetString() == FinalText);
    }

    [Fact]
    public async Task Decisions_AreRefusedForAnotherTenant_AndForAMemberWhoDoesNotOwnTheRun()
    {
        await using var world = await World.CreateAsync(ToolName);
        var runId = await world.StartAsync(world.Owner, ToolName);
        await world.WaitForStateAsync(runId, AgentRunState.WaitingForApproval);
        var callId = (await world.PendingAsync(world.Approver)).Single().GetProperty("toolCallId").GetString()!;
        var path = $"/api/lari/runs/{runId}/approvals/{Uri.EscapeDataString(callId)}";

        using var foreignTenant = await world.OtherTenantClientAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await foreignTenant.PostAsync(path + "/approve", null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await foreignTenant.PostAsync(path + "/reject", null, Ct)).StatusCode);
        Assert.Empty(await world.PendingAsync(foreignTenant));

        Assert.Equal(HttpStatusCode.NotFound, (await world.Other.PostAsync(path + "/approve", null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await world.Other.PostAsync(path + "/reject", null, Ct)).StatusCode);

        Assert.Equal(AgentRunState.WaitingForApproval, (await world.RunAsync(runId)).State);
        Assert.Equal(0, world.Tools.Calls);
    }

    [Fact]
    public async Task PrivilegedTool_NeedsThePrivilegedApprovalPermission_ForTheMemberWhoOwnsTheRun()
    {
        await using var world = await World.CreateAsync(PrivilegedToolName);
        var runId = await world.StartAsync(world.Owner, PrivilegedToolName);
        await world.WaitForStateAsync(runId, AgentRunState.WaitingForApproval);

        var item = (await world.PendingAsync(world.Owner)).Single(i => i.GetProperty("runId").GetGuid() == runId);
        Assert.True(item.GetProperty("requiresPrivilege").GetBoolean());
        Assert.False(item.GetProperty("canApprove").GetBoolean());
        var callId = item.GetProperty("toolCallId").GetString()!;
        var path = $"/api/lari/runs/{runId}/approvals/{Uri.EscapeDataString(callId)}";

        Assert.Equal(HttpStatusCode.Forbidden, (await world.Owner.PostAsync(path + "/approve", null, Ct)).StatusCode);
        Assert.Equal(0, world.Tools.Calls);

        // An administrator may approve it.
        Assert.Equal(HttpStatusCode.OK, (await world.Approver.PostAsync(path + "/approve", null, Ct)).StatusCode);
        Assert.Equal(AgentRunState.Completed, (await world.WaitForTerminalAsync(runId)).State);
        Assert.Equal(1, world.Tools.Calls);
    }

    [Fact]
    public async Task StatusCountMatchesTheInbox()
    {
        await using var world = await World.CreateAsync(ToolName);
        var runId = await world.StartAsync(world.Owner, ToolName);
        await world.WaitForStateAsync(runId, AgentRunState.WaitingForApproval);

        // The inbox total of the administrator is the figure of the System status screen (the first status call builds the cache
        // after the run paused, so it already includes it).
        using var inbox = await world.Admin.GetAsync("/api/lari/approvals/pending", Ct);
        Assert.Equal(HttpStatusCode.OK, inbox.StatusCode);
        var inboxTotal = (await inbox.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, Ct)).GetProperty("total").GetInt32();
        using var status = await world.Admin.GetAsync("/api/admin/system/status", Ct);
        Assert.Equal(HttpStatusCode.OK, status.StatusCode);
        var body = await status.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, Ct);

        Assert.Equal(1, inboxTotal);
        Assert.Equal(inboxTotal, body.GetProperty("approvals").GetProperty("pendingApprovals").GetInt32());
        Assert.Equal(0, body.GetProperty("approvals").GetProperty("backgroundPending").GetInt32());
        // The host section arrives with the retention, limits and thresholds of this install.
        var host = body.GetProperty("host");
        Assert.True(host.GetProperty("retention").GetArrayLength() > 0);
        Assert.Equal(8, host.GetProperty("limits").GetProperty("maxIterations").GetInt32());
        Assert.Equal(500, host.GetProperty("thresholds").GetProperty("latencyAmberMs").GetInt32());
        Assert.False(host.GetProperty("backup").GetProperty("monitored").GetBoolean());
        Assert.Contains(host.GetProperty("health").GetProperty("items").EnumerateArray(), item => item.GetProperty("name").GetString() == "storage");
    }

    [Fact]
    public async Task StorageAndHealth_AnswersTheAdministratorThroughTheRealHost_AndLimitsTheRefresh()
    {
        await using var world = await World.CreateAsync(ToolName);

        using var storage = await world.Admin.GetAsync("/api/admin/system/storage", Ct);
        Assert.Equal(HttpStatusCode.OK, storage.StatusCode);
        var text = await storage.Content.ReadAsStringAsync(Ct);
        using var document = JsonDocument.Parse(text);
        var root = document.RootElement;

        Assert.Equal(600, root.GetProperty("cacheSeconds").GetInt32());
        Assert.False(root.GetProperty("hostWithheld").GetBoolean());
        Assert.Equal(JsonValueKind.Array, root.GetProperty("tenant").GetProperty("sources").ValueKind);
        // The test host keeps its stores in memory: the host part says so instead of leaving a gap.
        Assert.Contains(root.GetProperty("host").GetProperty("sources").EnumerateArray(), card => card.GetProperty("key").GetString() == "persistence");
        // No secret and no absolute path leaves the endpoint.
        Assert.DoesNotContain(Password, text, StringComparison.Ordinal);
        Assert.DoesNotContain(Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar), text, StringComparison.OrdinalIgnoreCase);

        using var first = await world.Admin.PostAsync("/api/admin/system/storage/refresh", null, Ct);
        using var second = await world.Admin.PostAsync("/api/admin/system/storage/refresh", null, Ct);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
        Assert.True(second.Headers.RetryAfter is not null);
    }

    [Fact]
    public async Task GraphExplorerAndMemoryBrowse_AreAdministratorOnly_ThroughTheRealHost()
    {
        await using var world = await World.CreateAsync(ToolName);

        using var summary = await world.Admin.GetAsync("/api/admin/graph/summary", Ct);
        Assert.Equal(HttpStatusCode.OK, summary.StatusCode);
        var body = await summary.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, Ct);
        Assert.Equal(0, body.GetProperty("entities").GetInt32());
        using var entities = await world.Admin.GetAsync("/api/admin/graph/entities?q=ada", Ct);
        Assert.Equal(HttpStatusCode.OK, entities.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await world.Admin.GetAsync("/api/admin/graph/entities/nope", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await world.Admin.GetAsync("/api/lari/memories/browse", Ct)).StatusCode);

        Assert.Equal(HttpStatusCode.Forbidden, (await world.Owner.GetAsync("/api/admin/graph/summary", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await world.Owner.GetAsync("/api/lari/memories/browse", Ct)).StatusCode);
        using var anonymous = world.CreateAnonymousClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/admin/graph/summary", Ct)).StatusCode);
    }

    // ------------------------------------------------------------------------------------------------------------------------

    private sealed class ProbeTools
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);

        [LariTool(ToolName, Risk = ToolRisk.Write, RequiresApproval = true)]
        public string Probe(string target) { Interlocked.Increment(ref _calls); return ToolOutput; }

        [LariTool(PrivilegedToolName, Risk = ToolRisk.Privileged, RequiresApproval = true)]
        public string Privileged(string target) { Interlocked.Increment(ref _calls); return ToolOutput; }
    }

    private sealed class ApprovalChatClient : IChatClient
    {
        private readonly object _gate = new();
        private readonly List<IReadOnlyList<ChatMessage>> _requests = [];
        public string? NextTool { get; set; }

        public IReadOnlyList<IReadOnlyList<ChatMessage>> Requests { get { lock (_gate) return _requests.ToArray(); } }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, FinalText)));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            var snapshot = messages.ToArray();
            lock (_gate) _requests.Add(snapshot);
            var hasResult = snapshot.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Any();
            if (!hasResult && NextTool is { } tool)
            {
                yield return new ChatResponseUpdate(
                    ChatRole.Assistant,
                    [new FunctionCallContent("call-1", tool, new Dictionary<string, object?> { ["target"] = "card-1" })]);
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

    private sealed class Factory(IChatClient client) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("LARI_ENCRYPTION_KEY", "test-key-with-more-than-thirty-two-characters");
            builder.UseSetting("Agent:WorkingDirectory", Path.Combine(Path.GetTempPath(), "l4ri-approvals-inbox-tests"));
            builder.UseSetting("Frontend:BaseUrl", string.Empty);
            builder.UseSetting("Authentication:TenantBootstrapAllowlist", "default");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IChatClientProvider>();
                services.AddSingleton<IChatClientProvider>(new ChatProvider(client));
            });
        }
    }

    private sealed class World : IAsyncDisposable
    {
        private readonly Factory _factory;
        private readonly Guid _agentId;
        private HttpClient? _foreign;

        public ApprovalChatClient Chat { get; }
        public ProbeTools Tools { get; }
        public HttpClient Admin { get; }
        public HttpClient Approver { get; private set; } = null!;
        public HttpClient Owner { get; private set; } = null!;
        public HttpClient Other { get; private set; } = null!;
        public string OwnerId { get; private set; } = string.Empty;
        public string ApproverId { get; private set; } = string.Empty;
        public ISecurityAuditStore Audit => _factory.Services.GetRequiredService<ISecurityAuditStore>();

        private World(Factory factory, ApprovalChatClient chat, HttpClient admin, Guid agentId, ProbeTools tools)
        {
            _factory = factory;
            Chat = chat;
            Admin = admin;
            _agentId = agentId;
            Tools = tools;
        }

        public static async Task<World> CreateAsync(string toolName)
        {
            var chat = new ApprovalChatClient { NextTool = toolName };
            var factory = new Factory(chat);
            var admin = await CoreApiTestTenant.CreateAsync(factory);
            var tools = new ProbeTools();
            await factory.Services.GetRequiredService<InMemoryToolRegistry>().RegisterAsync(tools.GetType(), tools, "approval-inbox-test", Ct);
            await factory.Services.GetRequiredService<IModuleEnablementStore>().UpsertAsync(
                new ModuleEnablementRecord(admin.TenantId, "approval-inbox-test", true, DateTimeOffset.UtcNow, "test"), Ct);
            using (var module = await admin.Client.PutAsJsonAsync("/api/admin/modules/openrouter", new { isEnabled = true }, Ct))
            {
                Assert.Equal(HttpStatusCode.OK, module.StatusCode);
            }

            using var create = await admin.Client.PostAsJsonAsync("/api/admin/agents", new
            {
                name = "approval-inbox-agent",
                description = "Approvals inbox journey agent",
                systemPrompt = "You are a deterministic test agent.",
                chatClientName = "openrouter",
                modelId = "openai/gpt-4o-mini",
                temperature = 0.5,
                topP = 1.0,
                topK = 40,
                maxOutputTokens = 512,
                isEnabled = true,
                toolNames = new[] { ToolName, PrivilegedToolName },
                knowledgeBases = Array.Empty<string>(),
                tags = new[] { "approval-inbox-test" }
            }, Ct);
            Assert.True(create.StatusCode == HttpStatusCode.Created, await create.Content.ReadAsStringAsync(Ct));
            using var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync(Ct));
            var agentId = created.RootElement.GetProperty("id").GetGuid();

            var result = new World(factory, chat, admin.Client, agentId, tools);
            result.Approver = await result.ProfileClientAsync("approver", [BuiltInAccessProfiles.AdministratorId], []);
            result.ApproverId = await IdOfAsync(result.Approver);
            result.Owner = await result.ProfileClientAsync("owner", [], [LariPermissions.RunsExecute]);
            result.OwnerId = await IdOfAsync(result.Owner);
            result.Other = await result.ProfileClientAsync("other", [], [LariPermissions.RunsExecute]);
            return result;
        }

        private static async Task<string> IdOfAsync(HttpClient client)
            => (await client.GetFromJsonAsync<JsonElement>("/api/auth/me", JsonOptions, Ct)).GetProperty("userId").GetString()!;

        private async Task<HttpClient> ProfileClientAsync(string prefix, string[] profileIds, string[] permissions)
        {
            var ids = profileIds.ToList();
            if (permissions.Length > 0)
            {
                using var profile = await Admin.PostAsJsonAsync("/api/admin/access-profiles", new { name = $"{prefix} {Guid.NewGuid():N}", permissions }, Ct);
                Assert.Equal(HttpStatusCode.Created, profile.StatusCode);
                ids.Add((await profile.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, Ct)).GetProperty("id").GetString()!);
            }

            var userName = $"{prefix}-{Guid.NewGuid():N}"[..28];
            using var create = await Admin.PostAsJsonAsync(
                "/api/auth/profiles",
                new { userName, email = $"{userName}@example.test", displayName = userName, password = Password, profileIds = ids },
                Ct);
            Assert.Equal(HttpStatusCode.OK, create.StatusCode);
            var client = _factory.CreateClient();
            using var login = await client.PostAsJsonAsync("/api/auth/login", new { tenantId = "default", identifier = userName, password = Password }, Ct);
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            var token = (await login.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, Ct)).GetProperty("accessToken").GetString();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return client;
        }

        public HttpClient CreateAnonymousClient() => _factory.CreateClient();

        public async Task<HttpClient> OtherTenantClientAsync()
        {
            using var tenant = await Admin.PostAsJsonAsync("/api/admin/tenants", new { tenantId = "tenant-b", displayName = "Tenant B" }, Ct);
            Assert.Equal(HttpStatusCode.Created, tenant.StatusCode);
            using var mode = await Admin.PutAsJsonAsync("/api/admin/tenants/mode", new { tenantMode = "MultiTenant" }, Ct);
            Assert.Equal(HttpStatusCode.OK, mode.StatusCode);

            // The bootstrap administrator belongs to both tenants: sign it in to the other one.
            var me = await Admin.GetFromJsonAsync<JsonElement>("/api/auth/me", JsonOptions, Ct);
            var client = _factory.CreateClient();
            using var switched = await Admin.PostAsJsonAsync("/api/auth/switch-tenant", new { tenantId = "tenant-b" }, Ct);
            if (switched.IsSuccessStatusCode)
            {
                var token = (await switched.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, Ct)).GetProperty("accessToken").GetString();
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }
            else
            {
                Assert.Fail($"Could not sign in to the other tenant ({(int)switched.StatusCode}) for {me.GetProperty("userId").GetString()}.");
            }

            _foreign = client;
            return client;
        }

        public async Task<Guid> StartAsync(HttpClient client, string toolName)
        {
            Chat.NextTool = toolName;
            using var response = await client.PostAsJsonAsync("/api/lari/runs", new { agentId = _agentId, input = "please use the tool" }, Ct);
            Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
            return (await response.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, Ct)).GetProperty("runId").GetGuid();
        }

        public async Task<AgentRun> RunAsync(Guid runId)
            => (await _factory.Services.GetRequiredService<IRunStore>().GetAsync(new AgentRunId(runId), "default", Ct))!;

        public async Task WaitForStateAsync(Guid runId, AgentRunState state)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            while ((await RunAsync(runId)).State != state) await Task.Delay(50, timeout.Token);
        }

        public async Task<AgentRun> WaitForTerminalAsync(Guid runId)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            while (true)
            {
                var run = await RunAsync(runId);
                if (run.State is AgentRunState.Completed or AgentRunState.Failed or AgentRunState.Cancelled or AgentRunState.TimedOut) return run;
                await Task.Delay(50, timeout.Token);
            }
        }

        public async Task<IReadOnlyList<JsonElement>> PendingAsync(HttpClient client)
        {
            var body = await client.GetFromJsonAsync<JsonElement>("/api/lari/approvals/pending", JsonOptions, Ct);
            return body.GetProperty("items").EnumerateArray().Select(i => i.Clone()).ToList();
        }

        public async Task<IReadOnlyList<JsonElement>> HistoryItemsAsync(HttpClient client)
        {
            var body = await client.GetFromJsonAsync<JsonElement>("/api/lari/approvals/history", JsonOptions, Ct);
            return body.GetProperty("items").EnumerateArray().Select(i => i.Clone()).ToList();
        }

        public async Task<IReadOnlyList<JsonElement>> HistoryAsync(HttpClient client, string sessionId)
        {
            var body = await client.GetFromJsonAsync<JsonElement>($"/api/lari/sessions/{sessionId}/history", JsonOptions, Ct);
            return body.EnumerateArray().Select(i => i.Clone()).ToList();
        }

        public async Task<IReadOnlyList<AgentRunEvent>> EventsAsync(Guid runId)
            => await _factory.Services.GetRequiredService<IAgentRunEventStore>().GetByRunAsync(new AgentRunId(runId), 0, Ct);

        public async ValueTask DisposeAsync()
        {
            _foreign?.Dispose();
            Approver?.Dispose();
            Owner?.Dispose();
            Other?.Dispose();
            Admin.Dispose();
            await _factory.DisposeAsync();
        }
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Execution;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>Agent hooks authored through the admin API.</summary>
public sealed class CoreApiAgentHooksJourneyTests
{
    private const string ProbeTool = "hook_authoring_probe";
    private const string ApprovalTool = "hook_authoring_approval_probe";
    private const string TenantOnlyTool = "hook_authoring_tenant_a_only";
    private const string CommandId = "audit-log";
    private const string CommandText = "echo secret-command-text-must-not-leak";

    [Fact]
    public async Task CreateReturnsHooksAndUpdateKeepsClearsAndReplacesThem()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        await EnableProviderAsync(tenant.Client);
        var ct = TestContext.Current.CancellationToken;
        await RegisterToolsAsync(factory, tenant.TenantId, new ProbeTools());

        var create = await tenant.Client.PostAsJsonAsync(
            "/api/admin/agents",
            AgentPayload("hooked", [ToolHook("audit", "RunCompleted", ProbeTool, "type == 'RunCompleted'")]),
            ct);
        Assert.True(create.StatusCode == HttpStatusCode.Created, await create.Content.ReadAsStringAsync(ct));
        using var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync(ct));
        var agentId = created.RootElement.GetProperty("id").GetGuid();
        var hook = Assert.Single(created.RootElement.GetProperty("hooks").EnumerateArray());
        Assert.Equal("audit", hook.GetProperty("name").GetString());
        Assert.Equal("RunCompleted", hook.GetProperty("eventType").GetString());
        Assert.Equal("ExecuteTool", hook.GetProperty("actionType").GetString());
        Assert.Equal(ProbeTool, hook.GetProperty("target").GetString());
        Assert.True(hook.GetProperty("isEnabled").GetBoolean());
        Assert.Equal("type == 'RunCompleted'", hook.GetProperty("condition").GetString());
        Assert.Equal(5, hook.GetProperty("arguments").GetProperty("limit").GetInt32());

        var listed = await ListHooksAsync(tenant.Client, agentId, ct);
        Assert.Single(listed);

        var stored = await factory.Services.GetRequiredService<IAgentRegistry>()
            .GetAsync(new AgentId(agentId), tenant.TenantId, cancellationToken: ct);
        var storedHook = Assert.Single(stored!.Hooks);
        Assert.Equal(HookActionType.ExecuteTool, storedHook.Action.Type);
        var arguments = storedHook.Action.Arguments!;
        Assert.Equal(5L, arguments["limit"]);
        Assert.Equal(["a"], Assert.IsAssignableFrom<IEnumerable<object?>>(arguments["tags"]).ToArray());
        var nested = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(arguments["nested"]);
        Assert.Equal(true, nested["x"]);

        // PUT without hooks keeps what is stored.
        var keep = await tenant.Client.PutAsJsonAsync($"/api/admin/agents/{agentId}", AgentPayload("hooked", null), ct);
        Assert.Equal(HttpStatusCode.OK, keep.StatusCode);
        Assert.Single(await ListHooksAsync(tenant.Client, agentId, ct));

        // PUT with a list replaces.
        var replace = await tenant.Client.PutAsJsonAsync(
            $"/api/admin/agents/{agentId}",
            AgentPayload("hooked", [ToolHook("one", "RunStarted", ProbeTool), ToolHook("two", "RunFailed", ProbeTool)]),
            ct);
        Assert.Equal(HttpStatusCode.OK, replace.StatusCode);
        var replaced = await ListHooksAsync(tenant.Client, agentId, ct);
        Assert.Equal(["one", "two"], replaced.Select(item => item.GetProperty("name").GetString()).ToArray());

        // PUT with an empty list clears.
        var clear = await tenant.Client.PutAsJsonAsync($"/api/admin/agents/{agentId}", AgentPayload("hooked", []), ct);
        Assert.Equal(HttpStatusCode.OK, clear.StatusCode);
        Assert.Empty(await ListHooksAsync(tenant.Client, agentId, ct));
    }

    public static TheoryData<string> InvalidHookCases() => new()
    {
        "unknown-tool", "approval-tool", "bad-condition", "eleven", "duplicate-name", "long-name",
        "big-arguments", "deep-arguments", "output-delta", "reasoning-delta", "undefined-event", "undefined-action",
        "empty-name", "no-target", "unknown-event-name", "numeric-event", "numeric-event-string", "numeric-action",
        "hook-started-event", "hook-completed-event", "hook-failed-event"
    };

    [Theory]
    [MemberData(nameof(InvalidHookCases))]
    public async Task InvalidHooksAreRejectedAndWriteNothing(string kind)
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        await EnableProviderAsync(tenant.Client);
        var ct = TestContext.Current.CancellationToken;
        await RegisterToolsAsync(factory, tenant.TenantId, new ProbeTools());
        var baseline = await tenant.Client.PostAsJsonAsync(
            "/api/admin/agents", AgentPayload("baseline", [ToolHook("keep", "RunStarted", ProbeTool)]), ct);
        using var baselineBody = JsonDocument.Parse(await baseline.Content.ReadAsStringAsync(ct));
        var agentId = baselineBody.RootElement.GetProperty("id").GetGuid();

        var hooks = BuildInvalid(kind);
        var createResponse = await tenant.Client.PostAsJsonAsync("/api/admin/agents", AgentPayload("rejected", hooks), ct);
        Assert.Equal(HttpStatusCode.BadRequest, createResponse.StatusCode);
        var updateResponse = await tenant.Client.PutAsJsonAsync($"/api/admin/agents/{agentId}", AgentPayload("baseline", hooks), ct);
        Assert.Equal(HttpStatusCode.BadRequest, updateResponse.StatusCode);

        if (kind == "bad-condition")
        {
            using var error = JsonDocument.Parse(await updateResponse.Content.ReadAsStringAsync(ct));
            Assert.Contains("condition", error.RootElement.GetProperty("message").GetString(), StringComparison.OrdinalIgnoreCase);
        }

        // The failed update changed nothing, and the failed create stored nothing.
        var kept = await ListHooksAsync(tenant.Client, agentId, ct);
        Assert.Equal("keep", Assert.Single(kept).GetProperty("name").GetString());
        var registry = factory.Services.GetRequiredService<IAgentRegistry>();
        Assert.DoesNotContain(await registry.ListAsync(tenant.TenantId, ct), agent => agent.Name == "rejected");
    }

    [Fact]
    public async Task NumericHookEnumsAreRefusedWithAClearMessage()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        await EnableProviderAsync(tenant.Client);
        var ct = TestContext.Current.CancellationToken;
        await RegisterToolsAsync(factory, tenant.TenantId, new ProbeTools());

        var hooks = new object[] { new { name = "a", eventType = 5, actionType = "ExecuteTool", target = ProbeTool } };
        var response = await tenant.Client.PostAsJsonAsync("/api/admin/agents", AgentPayload("numeric", hooks), ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("eventType", await response.Content.ReadAsStringAsync(ct), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task NumericRiskIsRefusedByNameBinding()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        await EnableProviderAsync(tenant.Client);
        var ct = TestContext.Current.CancellationToken;

        var named = await tenant.Client.PostAsJsonAsync("/api/admin/agents", RiskPayload("risk-named", "ReadOnly"), ct);
        Assert.True(named.StatusCode == HttpStatusCode.Created, await named.Content.ReadAsStringAsync(ct));
        var numeric = await tenant.Client.PostAsJsonAsync("/api/admin/agents", RiskPayload("risk-numeric", 1), ct);
        Assert.Equal(HttpStatusCode.BadRequest, numeric.StatusCode);
    }

    private static object RiskPayload(string name, object risk) => new
    {
        name,
        description = "Risk binding test agent",
        systemPrompt = "You are a deterministic test agent.",
        chatClientName = "openrouter",
        modelId = "openai/gpt-4o-mini",
        isEnabled = true,
        toolNames = Array.Empty<string>(),
        knowledgeBases = Array.Empty<string>(),
        tags = new[] { "risk-binding-test" },
        risk
    };

    [Fact]
    public async Task CommandHooksAreSavedAsIdsForListedTenantsAndNeverLeakCommandText()
    {
        await using var factory = CommandFactory(["default"], withAllowlist: true);
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        await EnableProviderAsync(tenant.Client);
        var ct = TestContext.Current.CancellationToken;

        var discovery = await tenant.Client.GetStringAsync("/api/admin/hook-commands", ct);
        using (var document = JsonDocument.Parse(discovery))
        {
            Assert.True(document.RootElement.GetProperty("allowed").GetBoolean());
            Assert.Equal(CommandId, Assert.Single(document.RootElement.GetProperty("commands").EnumerateArray()).GetProperty("id").GetString());
        }
        Assert.DoesNotContain("secret-command-text", discovery);

        var create = await tenant.Client.PostAsJsonAsync(
            "/api/admin/agents",
            AgentPayload("commands", [
                new { name = "bash", eventType = "RunCompleted", actionType = "BashCommand", target = CommandId },
                new { name = "script", eventType = "RunFailed", actionType = "Script", target = CommandId }]),
            ct);
        Assert.True(create.StatusCode == HttpStatusCode.Created, await create.Content.ReadAsStringAsync(ct));
        var body = await create.Content.ReadAsStringAsync(ct);
        Assert.DoesNotContain("secret-command-text", body);
        using var created = JsonDocument.Parse(body);
        var hooks = created.RootElement.GetProperty("hooks").EnumerateArray().ToArray();
        Assert.Equal(["BashCommand", "Script"], hooks.Select(hook => hook.GetProperty("actionType").GetString()).ToArray());
        Assert.All(hooks, hook => Assert.Equal(CommandId, hook.GetProperty("target").GetString()));

        foreach (var invalid in new object[]
        {
            new { name = "x", eventType = "RunCompleted", actionType = "BashCommand", target = "not-registered" },
            new { name = "x", eventType = "RunCompleted", actionType = "Script", target = CommandId,
                  arguments = new { a = 1 } },
            new { name = "x", eventType = "RunCompleted", actionType = "BashCommand", target = CommandText }
        })
        {
            var response = await tenant.Client.PostAsJsonAsync("/api/admin/agents", AgentPayload("invalid", [invalid]), ct);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.DoesNotContain("secret-command-text", await response.Content.ReadAsStringAsync(ct));
        }
    }

    [Fact]
    public async Task CommandHooksAreForbiddenForTenantsNotListedAndBadRequestWithoutAllowlist()
    {
        await using var unlisted = CommandFactory([], withAllowlist: true);
        await using var unlistedTenant = await CoreApiTestTenant.CreateAsync(unlisted);
        await EnableProviderAsync(unlistedTenant.Client);
        var ct = TestContext.Current.CancellationToken;
        var forbidden = await unlistedTenant.Client.PostAsJsonAsync(
            "/api/admin/agents",
            AgentPayload("commands", [new { name = "bash", eventType = "RunCompleted", actionType = "BashCommand", target = CommandId }]),
            ct);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        var discovery = await unlistedTenant.Client.GetStringAsync("/api/admin/hook-commands", ct);
        using (var document = JsonDocument.Parse(discovery))
        {
            Assert.False(document.RootElement.GetProperty("allowed").GetBoolean());
            Assert.Empty(document.RootElement.GetProperty("commands").EnumerateArray());
        }

        await using var noAllowlist = CommandFactory(["default"], withAllowlist: false);
        await using var listedTenant = await CoreApiTestTenant.CreateAsync(noAllowlist);
        await EnableProviderAsync(listedTenant.Client);
        var badRequest = await listedTenant.Client.PostAsJsonAsync(
            "/api/admin/agents",
            AgentPayload("commands", [new { name = "bash", eventType = "RunCompleted", actionType = "Script", target = CommandId }]),
            ct);
        Assert.Equal(HttpStatusCode.BadRequest, badRequest.StatusCode);
        var noAllowlistDiscovery = await listedTenant.Client.GetStringAsync("/api/admin/hook-commands", ct);
        using var noAllowlistDocument = JsonDocument.Parse(noAllowlistDiscovery);
        Assert.False(noAllowlistDocument.RootElement.GetProperty("allowed").GetBoolean());
    }

    [Fact]
    public async Task OtherTenantsCannotTouchHooksOrNameToolsOfAnotherTenant()
    {
        await using var factory = new CoreApiFactory();
        await using var tenantA = await CoreApiTestTenant.CreateAsync(factory);
        await EnableProviderAsync(tenantA.Client);
        await using var tenantB = await CoreApiTestTenant.CreateAdditionalAsync(factory, tenantA);
        await EnableProviderAsync(tenantB.Client);
        var ct = TestContext.Current.CancellationToken;
        await RegisterToolsAsync(factory, tenantA.TenantId, new ProbeTools());
        await RegisterToolsAsync(factory, tenantB.TenantId, new ProbeTools());
        await RegisterToolsAsync(factory, tenantA.TenantId, new TenantAOnlyTool(), "hook-tenant-a-only");

        var create = await tenantA.Client.PostAsJsonAsync(
            "/api/admin/agents", AgentPayload("agent-a", [ToolHook("a", "RunStarted", TenantOnlyTool)]), ct);
        Assert.True(create.StatusCode == HttpStatusCode.Created, await create.Content.ReadAsStringAsync(ct));
        using var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync(ct));
        var agentId = created.RootElement.GetProperty("id").GetGuid();

        var replace = await tenantB.Client.PutAsJsonAsync(
            $"/api/admin/agents/{agentId}", AgentPayload("agent-a", [ToolHook("b", "RunStarted", ProbeTool)]), ct);
        Assert.Equal(HttpStatusCode.NotFound, replace.StatusCode);
        var clear = await tenantB.Client.PutAsJsonAsync($"/api/admin/agents/{agentId}", AgentPayload("agent-a", []), ct);
        Assert.Equal(HttpStatusCode.NotFound, clear.StatusCode);
        Assert.DoesNotContain(agentId.ToString(), await tenantB.Client.GetStringAsync("/api/admin/agents", ct));
        Assert.Equal("a", Assert.Single(await ListHooksAsync(tenantA.Client, agentId, ct)).GetProperty("name").GetString());

        var foreignTool = await tenantB.Client.PostAsJsonAsync(
            "/api/admin/agents", AgentPayload("agent-b", [ToolHook("b", "RunStarted", TenantOnlyTool)]), ct);
        Assert.Equal(HttpStatusCode.BadRequest, foreignTool.StatusCode);
    }

    [Fact]
    public async Task SavedExecuteToolHookRunsForMatchingEventsOnly()
    {
        var probe = new ProbeTools();
        var logs = new System.Collections.Concurrent.ConcurrentQueue<string>();
        await using var factory = new CoreApiFactory
        {
            TestServiceConfiguration = services =>
            {
                services.RemoveAll<IChatClientProvider>();
                services.AddSingleton<IChatClientProvider>(new EchoChatClientProvider());
                services.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(new CaptureLoggerProvider(logs));
            }
        };
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        await EnableProviderAsync(tenant.Client);
        var ct = TestContext.Current.CancellationToken;
        await RegisterToolsAsync(factory, tenant.TenantId, probe);

        var create = await tenant.Client.PostAsJsonAsync(
            "/api/admin/agents",
            AgentPayload("firing", [
                // Fails at run time (the probe takes no arguments), and must not stop the hooks after it.
                ToolHook("fails", "RunCompleted", ProbeTool),
                ToolHook("matches", "RunCompleted", ProbeTool, "type == 'RunCompleted'", withArguments: false),
                ToolHook("condition-fails", "RunCompleted", ProbeTool, "agent == 'someone-else'", withArguments: false),
                ToolHook("other-event", "RunFailed", ProbeTool, withArguments: false)]),
            ct);
        Assert.True(create.StatusCode == HttpStatusCode.Created, await create.Content.ReadAsStringAsync(ct));
        using var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync(ct));
        var agentId = created.RootElement.GetProperty("id").GetGuid();

        var run = await tenant.Client.PostAsJsonAsync("/api/lari/runs", new { agentId, input = "hello" }, ct);
        Assert.Equal(HttpStatusCode.OK, run.StatusCode);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        while (probe.Calls == 0)
        {
            await Task.Delay(50, timeout.Token);
        }

        // Give a wrongly firing hook time to show up before asserting the exact count.
        await Task.Delay(500, ct);
        Assert.Equal(1, probe.Calls);
        Assert.Contains(logs, line => line.Contains("Hook fails (ExecuteTool)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HookExecutionsAreReportedAsRunEventsInOrder_AndNeverTriggerHooksThemselves()
    {
        var probe = new ProbeTools();
        await using var factory = new CoreApiFactory
        {
            TestServiceConfiguration = services =>
            {
                services.RemoveAll<IChatClientProvider>();
                services.AddSingleton<IChatClientProvider>(new EchoChatClientProvider());
            }
        };
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        await EnableProviderAsync(tenant.Client);
        var ct = TestContext.Current.CancellationToken;
        await RegisterToolsAsync(factory, tenant.TenantId, probe);

        var create = await tenant.Client.PostAsJsonAsync(
            "/api/admin/agents",
            AgentPayload("reported", [
                // Fails at run time (the probe takes no arguments); the arguments hold a secret that must never be reported.
                ToolHook("fails", "RunCompleted", ProbeTool, withArguments: true),
                ToolHook("matches", "RunCompleted", ProbeTool, "type == 'RunCompleted'", withArguments: false),
                ToolHook("condition-fails", "RunCompleted", ProbeTool, "agent == 'someone-else'", withArguments: false)]),
            ct);
        Assert.True(create.StatusCode == HttpStatusCode.Created, await create.Content.ReadAsStringAsync(ct));
        using var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync(ct));
        var agentId = created.RootElement.GetProperty("id").GetGuid();

        var run = await tenant.Client.PostAsJsonAsync("/api/lari/runs", new { agentId, input = "hello" }, ct);
        Assert.Equal(HttpStatusCode.OK, run.StatusCode);
        using var runBody = JsonDocument.Parse(await run.Content.ReadAsStringAsync(ct));
        var runId = runBody.RootElement.GetProperty("runId").GetGuid();

        JsonElement[] events = [];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        while (!events.Any(item => item.GetProperty("type").GetString() == "HookCompleted"))
        {
            await Task.Delay(50, timeout.Token);
            using var document = JsonDocument.Parse(await tenant.Client.GetStringAsync($"/api/lari/runs/{runId}/events", ct));
            events = document.RootElement.EnumerateArray().Select(item => item.Clone()).ToArray();
        }

        // The hook events follow the event they ran for, in order, and each hook has a started and an end event.
        var hookEvents = events.Where(item => item.GetProperty("type").GetString()!.StartsWith("Hook", StringComparison.Ordinal)).ToArray();
        Assert.Equal(
            ["HookStarted", "HookFailed", "HookStarted", "HookCompleted"],
            hookEvents.Select(item => item.GetProperty("type").GetString()).ToArray());
        var sequences = events.Select(item => item.GetProperty("sequence").GetInt64()).ToArray();
        Assert.Equal(sequences.OrderBy(value => value), sequences);
        Assert.Equal(sequences.Length, sequences.Distinct().Count());
        var runCompleted = events.Single(item => item.GetProperty("type").GetString() == "RunCompleted");
        Assert.All(hookEvents, item => Assert.True(
            item.GetProperty("sequence").GetInt64() > runCompleted.GetProperty("sequence").GetInt64()));

        var failed = hookEvents[1].GetProperty("data");
        Assert.Equal("fails", failed.GetProperty("hookName").GetString());
        Assert.Equal("agent", failed.GetProperty("scope").GetString());
        Assert.Equal("RunCompleted", failed.GetProperty("triggerEventType").GetString());
        Assert.Equal("ExecuteTool", failed.GetProperty("actionType").GetString());
        Assert.Equal(ProbeTool, failed.GetProperty("target").GetString());
        Assert.Equal("failed", failed.GetProperty("outcome").GetString());
        Assert.False(string.IsNullOrWhiteSpace(failed.GetProperty("error").GetString()));
        Assert.True(failed.GetProperty("durationMs").GetInt64() >= 0);
        var completed = hookEvents[3].GetProperty("data");
        Assert.Equal("matches", completed.GetProperty("hookName").GetString());
        Assert.Equal("completed", completed.GetProperty("outcome").GetString());
        Assert.False(completed.TryGetProperty("error", out _));

        // Reporting adds no arguments and no command text, and the run outcome is unchanged.
        Assert.DoesNotContain("\"limit\"", JsonSerializer.Serialize(hookEvents));
        Assert.Equal("RunCompleted", events.Last(item => !item.GetProperty("type").GetString()!.StartsWith("Hook", StringComparison.Ordinal))
            .GetProperty("type").GetString());

        // Hook events never trigger hooks: the matching hook ran exactly once, and no event type repeats its pair.
        await Task.Delay(500, ct);
        Assert.Equal(1, probe.Calls);
        using var finalDocument = JsonDocument.Parse(await tenant.Client.GetStringAsync($"/api/lari/runs/{runId}/events", ct));
        Assert.Equal(4, finalDocument.RootElement.EnumerateArray().Count(
            item => item.GetProperty("type").GetString()!.StartsWith("Hook", StringComparison.Ordinal)));
    }

    private static CoreApiFactory CommandFactory(string[] tenants, bool withAllowlist)
    {
        var settings = new Dictionary<string, string?>();
        for (var index = 0; index < tenants.Length; index++)
        {
            settings[$"Runtime:Hooks:CommandHookTenants:{index}"] = tenants[index];
        }

        return new CoreApiFactory
        {
            Settings = settings,
            TestServiceConfiguration = services =>
            {
                if (withAllowlist)
                {
                    services.AddSingleton(new HookCommandAllowlist(
                        new Dictionary<string, string> { [CommandId] = CommandText }));
                }
            }
        };
    }

    private static object[] BuildInvalid(string kind) => kind switch
    {
        "unknown-tool" => [ToolHook("a", "RunStarted", "no_such_tool")],
        "approval-tool" => [ToolHook("a", "RunStarted", ApprovalTool)],
        "bad-condition" => [ToolHook("a", "RunStarted", ProbeTool, "message ~~ 'x'")],
        "eleven" => Enumerable.Range(0, 11).Select(index => ToolHook($"h{index}", "RunStarted", ProbeTool)).ToArray(),
        "duplicate-name" => [ToolHook("Same", "RunStarted", ProbeTool), ToolHook("same", "RunFailed", ProbeTool)],
        "long-name" => [ToolHook(new string('n', 101), "RunStarted", ProbeTool)],
        "big-arguments" => [new { name = "a", eventType = "RunStarted", actionType = "ExecuteTool", target = ProbeTool,
                                  arguments = new { text = new string('x', 9 * 1024) } }],
        "deep-arguments" => [new { name = "a", eventType = "RunStarted", actionType = "ExecuteTool", target = ProbeTool,
                                   arguments = new { l1 = new { l2 = new { l3 = new { l4 = new { l5 = new { x = 1 } } } } } } }],
        "output-delta" => [ToolHook("a", "OutputDeltaProduced", ProbeTool)],
        "reasoning-delta" => [ToolHook("a", "ReasoningDeltaProduced", ProbeTool)],
        "undefined-event" => [new { name = "a", eventType = 9999, actionType = "ExecuteTool", target = ProbeTool }],
        "undefined-action" => [new { name = "a", eventType = "RunStarted", actionType = 99, target = ProbeTool }],
        "empty-name" => [ToolHook("  ", "RunStarted", ProbeTool)],
        "no-target" => [new { name = "a", eventType = "RunStarted", actionType = "ExecuteTool", target = "" }],
        "numeric-event" => [new { name = "a", eventType = 5, actionType = "ExecuteTool", target = ProbeTool }],
        "numeric-event-string" => [new { name = "a", eventType = "5", actionType = "ExecuteTool", target = ProbeTool }],
        "numeric-action" => [new { name = "a", eventType = "RunStarted", actionType = 0, target = ProbeTool }],
        "hook-started-event" => [ToolHook("a", "HookStarted", ProbeTool)],
        "hook-completed-event" => [ToolHook("a", "HookCompleted", ProbeTool)],
        "hook-failed-event" => [ToolHook("a", "HookFailed", ProbeTool)],
        "unknown-event-name" => [new { name = "a", eventType = "NotAnEvent", actionType = "ExecuteTool", target = ProbeTool }],
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static object ToolHook(
        string name, string eventType, string tool, string? condition = null, bool withArguments = true) => new
    {
        name,
        eventType,
        actionType = "ExecuteTool",
        target = tool,
        isEnabled = true,
        condition,
        arguments = withArguments
            ? new Dictionary<string, object>
            {
                ["limit"] = 5,
                ["tags"] = new[] { "a" },
                ["nested"] = new { x = true }
            }
            : null
    };

    private static object AgentPayload(string name, IReadOnlyList<object>? hooks) => new
    {
        name,
        description = "Hook authoring test agent",
        systemPrompt = "You are a deterministic test agent.",
        chatClientName = "openrouter",
        modelId = "openai/gpt-4o-mini",
        temperature = 0.5,
        topP = 1.0,
        topK = 40,
        maxOutputTokens = 512,
        isEnabled = true,
        toolNames = Array.Empty<string>(),
        knowledgeBases = Array.Empty<string>(),
        tags = new[] { "hook-authoring-test" },
        hooks
    };

    private static async Task EnableProviderAsync(HttpClient client)
    {
        using var response = await client.PutAsJsonAsync(
            "/api/admin/modules/openrouter", new { isEnabled = true }, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static async Task<JsonElement[]> ListHooksAsync(HttpClient client, Guid agentId, CancellationToken ct)
    {
        using var document = JsonDocument.Parse(await client.GetStringAsync("/api/admin/agents", ct));
        var agent = document.RootElement.EnumerateArray().Single(item => item.GetProperty("id").GetGuid() == agentId);
        return agent.GetProperty("hooks").EnumerateArray().Select(item => item.Clone()).ToArray();
    }

    private static async Task RegisterToolsAsync(
        CoreApiFactory factory, string tenantId, object tools, string moduleName = "hook-authoring-test")
    {
        var registry = factory.Services.GetRequiredService<InMemoryToolRegistry>();
        await registry.RegisterAsync(tools.GetType(), tools, moduleName, TestContext.Current.CancellationToken);
        await factory.Services.GetRequiredService<IModuleEnablementStore>().UpsertAsync(
            new ModuleEnablementRecord(tenantId, moduleName, true, DateTimeOffset.UtcNow, "hook-authoring-test"),
            TestContext.Current.CancellationToken);
    }

    private sealed class ProbeTools
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);

        [LariTool(ProbeTool)]
        public string Probe() { Interlocked.Increment(ref _calls); return "ok"; }

        [LariTool(ApprovalTool, Risk = ToolRisk.Privileged, RequiresApproval = true)]
        public string NeedsApproval() => "never";
    }

    private sealed class CaptureLoggerProvider(System.Collections.Concurrent.ConcurrentQueue<string> sink)
        : Microsoft.Extensions.Logging.ILoggerProvider
    {
        public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) => new CaptureLogger(sink);
        public void Dispose() { }

        private sealed class CaptureLogger(System.Collections.Concurrent.ConcurrentQueue<string> sink)
            : Microsoft.Extensions.Logging.ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => logLevel >= Microsoft.Extensions.Logging.LogLevel.Warning;
            public void Log<TState>(
                Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
                Exception? exception, Func<TState, Exception?, string> formatter)
                => sink.Enqueue(formatter(state, exception) + (exception is null ? string.Empty : " EX " + exception.Message));
        }
    }

    private sealed class TenantAOnlyTool
    {
        [LariTool(TenantOnlyTool)]
        public string Probe() => "a";
    }

    private sealed class EchoChatClientProvider : IChatClientProvider
    {
        private static readonly IChatClient Client = new EchoChatClient();
        public IChatClient? GetClient(string? name = null) => Client;
        public IReadOnlyList<string> GetRegisteredClientNames() => ["openrouter"];
        public ValueTask<IChatClient?> GetClientAsync(string? name, string? tenantId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IChatClient?>(Client);
    }

    private sealed class EchoChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Echo")));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "Echo");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}

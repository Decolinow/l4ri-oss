using System.Reflection;
using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.BackgroundActions.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Tools.BuiltIn;
using Xunit;

namespace Lari.AI.Runtime.Tests.BackgroundActions;

/// <summary>get_background_action / list_background_actions: the only way a model learns what became of an action, and only for its own.</summary>
public class BackgroundActionToolsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Rig
    {
        public BackgroundHarness H { get; } = new();
        public BackgroundActionTools Tools { get; }

        public Rig()
        {
            H.AddTool("send_email");
            H.AddTool("lookup", ToolRisk.ReadOnly, requiresApproval: false);
            Tools = new BackgroundActionTools(H.Service, H.Runs);
        }

        /// <summary>A run of <paramref name="agent"/> for <paramref name="user"/> in <paramref name="tenant"/>, the way the runtime would have stored it.</summary>
        public async Task<ToolInvocationContext> RunAsync(AgentDefinition? agent = null, string? user = null, string? tenant = null, string? session = "session-1")
        {
            agent ??= H.Agent;
            var runId = AgentRunId.Create();
            await H.Runs.CreateAsync(
                new AgentRun(runId, agent.Id, agent.VersionId, AgentRunState.Running, "hi", tenant ?? BackgroundHarness.Tenant, H.Clock.GetUtcNow())
                {
                    UserId = user ?? BackgroundHarness.User,
                    SessionId = session
                },
                Ct);
            return new ToolInvocationContext("call-x", BackgroundActionTools.GetToolName, "{}", runId, tenant ?? BackgroundHarness.Tenant)
            {
                UserId = user ?? BackgroundHarness.User,
                SessionId = session ?? string.Empty
            };
        }

        public Task<(BackgroundAction Action, bool Created)> Request(string tool = "send_email", string? user = null, string? tenant = null, Guid? agentId = null, string? session = "session-1")
            => H.RequestAsync(tool, """{"to":"x"}""", user, tenant, agentId, sessionId: session);
    }

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static string NotFoundJson => """{"error":"not_found","message":"No background action with that id is available to this agent."}""";

    [Fact]
    public async Task Get_ReturnsStatusDecisionAndTimes_ForTheOwnActionOfTheSameAgentAndUser()
    {
        var rig = new Rig();
        var (action, _) = await rig.Request();
        await rig.H.Service.ApproveAsync(BackgroundHarness.Tenant, action.Id, "approver-1", Ct);
        var context = await rig.RunAsync();

        var json = Parse(await rig.Tools.GetBackgroundAction(context, action.Id, Ct));

        Assert.Equal(action.Id, json.GetProperty("actionId").GetString());
        Assert.Equal("send_email", json.GetProperty("toolName").GetString());
        Assert.Equal("Approved", json.GetProperty("status").GetString());
        Assert.Equal("user", json.GetProperty("decidedBy").GetString());
        Assert.True(json.TryGetProperty("requestedAt", out _));
        Assert.True(json.TryGetProperty("decidedAt", out _));
        Assert.Equal(JsonValueKind.Null, json.GetProperty("finishedAt").ValueKind);
        // The model gets a label, not the approver's user id.
        Assert.DoesNotContain("approver-1", json.GetRawText());
    }

    [Fact]
    public async Task Get_ReturnsTheResultOfASucceededAction_AndTheErrorOfAFailedOne()
    {
        var rig = new Rig();
        rig.H.Invoker.Handlers["send_email"] = (ctx, _) => Task.FromResult(new ToolInvocationResult(ctx.ToolUseId, "message sent"));
        var ok = await rig.H.RequestApprovedAsync();
        var failing = await rig.H.RequestApprovedAsync("lookup");
        rig.H.Invoker.Handlers["lookup"] = (_, _) => throw new InvalidOperationException("boom");
        await rig.H.Executor.ProcessAvailableAsync(Ct);
        var context = await rig.RunAsync();

        var succeeded = Parse(await rig.Tools.GetBackgroundAction(context, ok.Id, Ct));
        var failed = Parse(await rig.Tools.GetBackgroundAction(context, failing.Id, Ct));

        Assert.Equal("Succeeded", succeeded.GetProperty("status").GetString());
        Assert.Equal("message sent", succeeded.GetProperty("result").GetString());
        Assert.Equal("Failed", failed.GetProperty("status").GetString());
        Assert.Contains("boom", failed.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Get_ShowsTheReasonOfADeniedAction()
    {
        var rig = new Rig();
        var (action, _) = await rig.Request();
        await rig.H.Service.RejectAsync(BackgroundHarness.Tenant, action.Id, "reviewer", "too risky", Ct);
        var context = await rig.RunAsync();

        var json = Parse(await rig.Tools.GetBackgroundAction(context, action.Id, Ct));

        Assert.Equal("Rejected", json.GetProperty("status").GetString());
        Assert.Equal("too risky", json.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Get_CapsAndRedactsTheResult()
    {
        var rig = new Rig();
        var (action, _) = await rig.Request();
        var stored = (await rig.H.Store.GetAsync(BackgroundHarness.Tenant, action.Id, Ct))!;
        var big = """{"password":"p4ssw0rd-secret"} """ + new string('y', 60_000);
        await rig.H.Store.TryUpdateAsync(
            stored.Approve("a", null, rig.H.Clock.GetUtcNow()) with { Result = big }, stored.Version, Ct);
        var context = await rig.RunAsync();

        var json = Parse(await rig.Tools.GetBackgroundAction(context, action.Id, Ct));

        Assert.DoesNotContain("p4ssw0rd-secret", json.GetRawText());
        Assert.True(json.GetProperty("result").GetString()!.Length <= 32_000);
        Assert.True(json.GetProperty("resultTruncated").GetBoolean());
    }

    [Fact]
    public async Task Get_OfAnotherTenantsUsersOrAgentsAction_AnswersExactlyLikeAnUnknownId()
    {
        var rig = new Rig();
        var otherAgent = AgentDefinitions.CreateDefault("Other", "d", "p");
        rig.H.Agents.Register(otherAgent);
        var (mine, _) = await rig.Request();
        var (otherUser, _) = await rig.Request(user: "user-2");
        var (otherAgentsAction, _) = await rig.Request(agentId: otherAgent.Id.Value);
        var (otherTenant, _) = await rig.Request(tenant: "tenant-2");
        var context = await rig.RunAsync();

        var unknown = await rig.Tools.GetBackgroundAction(context, BackgroundActionId.New(), Ct);

        Assert.Equal(NotFoundJson, unknown);
        Assert.Equal(unknown, await rig.Tools.GetBackgroundAction(context, otherUser.Id, Ct));
        Assert.Equal(unknown, await rig.Tools.GetBackgroundAction(context, otherAgentsAction.Id, Ct));
        Assert.Equal(unknown, await rig.Tools.GetBackgroundAction(context, otherTenant.Id, Ct));
        Assert.Equal(unknown, await rig.Tools.GetBackgroundAction(context, "garbage", Ct));
        Assert.Equal(unknown, await rig.Tools.GetBackgroundAction(context, "", Ct));
        Assert.NotEqual(unknown, await rig.Tools.GetBackgroundAction(context, mine.Id, Ct));
    }

    [Fact]
    public async Task Get_FromARunOfAnotherTenant_SeesNothingEvenWithAValidId()
    {
        var rig = new Rig();
        var (mine, _) = await rig.Request();
        var foreign = await rig.RunAsync(tenant: "tenant-2");

        Assert.Equal(NotFoundJson, await rig.Tools.GetBackgroundAction(foreign, mine.Id, Ct));
    }

    [Fact]
    public async Task Get_WithoutAKnownRunOrUser_SeesNothing()
    {
        var rig = new Rig();
        var (mine, _) = await rig.Request();
        var unknownRun = new ToolInvocationContext("c", "get_background_action", "{}", AgentRunId.Create(), BackgroundHarness.Tenant) { UserId = BackgroundHarness.User };
        var noUser = (await rig.RunAsync()) with { UserId = string.Empty };

        Assert.Equal(NotFoundJson, await rig.Tools.GetBackgroundAction(unknownRun, mine.Id, Ct));
        Assert.Equal(NotFoundJson, await rig.Tools.GetBackgroundAction(noUser, mine.Id, Ct));
    }

    [Fact]
    public async Task List_ReturnsOnlyTheActionsOfThisAgentUserAndTenant_NewestFirst_WithoutResults()
    {
        var rig = new Rig();
        var otherAgent = AgentDefinitions.CreateDefault("Other", "d", "p");
        rig.H.Agents.Register(otherAgent);
        var (first, _) = await rig.Request();
        rig.H.Clock.Advance(TimeSpan.FromMinutes(1));
        var (second, _) = await rig.Request("lookup");
        await rig.Request(user: "user-2");
        await rig.Request(agentId: otherAgent.Id.Value);
        await rig.Request(tenant: "tenant-2");
        var context = await rig.RunAsync();

        var json = Parse(await rig.Tools.ListBackgroundActions(context, cancellationToken: Ct));

        var ids = json.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("actionId").GetString()).ToArray();
        Assert.Equal([second.Id, first.Id], ids);
        Assert.All(json.GetProperty("items").EnumerateArray(), item => Assert.False(item.TryGetProperty("result", out _)));
        Assert.Equal(JsonValueKind.Null, json.GetProperty("nextCursor").ValueKind);
    }

    [Fact]
    public async Task List_FiltersByStatusToolSinceAndSession()
    {
        var rig = new Rig();
        var (old, _) = await rig.Request("send_email", session: "s-old");
        await rig.H.Service.RejectAsync(BackgroundHarness.Tenant, old.Id, "r", "no", Ct);
        rig.H.Clock.Advance(TimeSpan.FromHours(2));
        var (pending, _) = await rig.Request("send_email", session: "session-1");
        rig.H.Clock.Advance(TimeSpan.FromSeconds(1));
        var (queued, _) = await rig.Request("lookup", session: "session-1");
        var context = await rig.RunAsync(session: "session-1");

        async Task<string[]> Ids(string? status = null, string? tool = null, string? since = null, bool sessionOnly = false)
            => Parse(await rig.Tools.ListBackgroundActions(context, status, tool, since, 10, null, sessionOnly, Ct))
                .GetProperty("items").EnumerateArray().Select(i => i.GetProperty("actionId").GetString()!).ToArray();

        Assert.Equal([old.Id], await Ids(status: "rejected"));
        Assert.Equal([pending.Id], await Ids(status: "PendingApproval"));
        Assert.Equal([queued.Id], await Ids(tool: "lookup"));
        Assert.Equal([queued.Id, pending.Id], await Ids(since: BackgroundHarness.Start.AddHours(1).ToString("O")));
        Assert.Equal([queued.Id, pending.Id], await Ids(sessionOnly: true));
        Assert.Equal(3, (await Ids()).Length);
    }

    [Fact]
    public async Task List_PagesWithACursor()
    {
        var rig = new Rig();
        var made = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            made.Add((await rig.Request()).Action.Id);
            rig.H.Clock.Advance(TimeSpan.FromSeconds(1));
        }

        var context = await rig.RunAsync();
        var seen = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var page = Parse(await rig.Tools.ListBackgroundActions(context, limit: 2, cursor: cursor, cancellationToken: Ct));
            seen.AddRange(page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("actionId").GetString()!));
            cursor = page.GetProperty("nextCursor").GetString();
            pages++;
        }
        while (cursor is not null && pages < 10);

        Assert.Equal(3, pages);
        Assert.Equal(Enumerable.Reverse(made).ToArray(), seen.ToArray());
    }

    [Fact]
    public async Task List_RejectsBadFilters_WithAnErrorTheModelCanReadInsteadOfThrowing()
    {
        var rig = new Rig();
        var context = await rig.RunAsync();

        Assert.Equal("invalid_status", Parse(await rig.Tools.ListBackgroundActions(context, status: "bogus", cancellationToken: Ct)).GetProperty("error").GetString());
        Assert.Equal("invalid_since", Parse(await rig.Tools.ListBackgroundActions(context, since: "yesterday-ish", cancellationToken: Ct)).GetProperty("error").GetString());
        Assert.Equal("invalid_cursor", Parse(await rig.Tools.ListBackgroundActions(context, cursor: "!!!", cancellationToken: Ct)).GetProperty("error").GetString());
    }

    [Fact]
    public async Task List_ClampsTheLimit()
    {
        var rig = new Rig();
        for (var i = 0; i < 3; i++)
        {
            await rig.Request();
        }

        var context = await rig.RunAsync();

        Assert.Equal(3, Parse(await rig.Tools.ListBackgroundActions(context, limit: 9999, cancellationToken: Ct)).GetProperty("items").GetArrayLength());
        Assert.Equal(3, Parse(await rig.Tools.ListBackgroundActions(context, limit: 0, cancellationToken: Ct)).GetProperty("items").GetArrayLength());
    }

    // --- the tools' declarations ---

    private static LariToolAttribute Declaration(string method)
        => typeof(BackgroundActionTools).GetMethod(method)!.GetCustomAttribute<LariToolAttribute>()!;

    [Fact]
    public void TheQueryToolsAreReadOnly_NeedNoApproval_AndRunInline()
    {
        foreach (var method in new[] { nameof(BackgroundActionTools.GetBackgroundAction), nameof(BackgroundActionTools.ListBackgroundActions) })
        {
            var attribute = Declaration(method);
            Assert.Equal(ToolRisk.ReadOnly, attribute.Risk);
            Assert.False(attribute.RequiresApproval);
            Assert.Equal(ToolExecutionMode.Inline, attribute.ExecutionMode);
        }

        Assert.Equal("get_background_action", Declaration(nameof(BackgroundActionTools.GetBackgroundAction)).Name);
        Assert.Equal("list_background_actions", Declaration(nameof(BackgroundActionTools.ListBackgroundActions)).Name);
    }

    [Fact]
    public void TheAnnotationsAreTheOnesTheChatShows()
    {
        Assert.Equal("Checking background action ${actionId}", Declaration(nameof(BackgroundActionTools.GetBackgroundAction)).Annotation);
        Assert.Equal("Listing background actions", Declaration(nameof(BackgroundActionTools.ListBackgroundActions)).Annotation);
    }
}

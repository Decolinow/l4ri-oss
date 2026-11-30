using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Integrations.Domain;
using Lari.AI.Core.Integrations.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Integrations.ManagedApi;
using Lari.Samples.Common;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.Samples.GovernedTools;

/// <summary>What a run of the example produced, for the smoke test.</summary>
/// <param name="Host">The host (disposed when the run ends; its recorded state stays readable).</param>
/// <param name="Runs">The events of each named run, in order.</param>
/// <param name="Notes">Facts the scenarios established, keyed by name.</param>
public sealed record GovernedResult(
    GovernedHost Host,
    IReadOnlyDictionary<string, IReadOnlyList<AgentRunEvent>> Runs,
    IReadOnlyDictionary<string, string> Notes);

/// <summary>The scenario of the governed tools example, separated from <c>Main</c> so a test can run it.</summary>
public static class GovernedToolsApp
{
    /// <summary>Runs the example and prints it. Returns 0 on success, 2 when real mode was asked for (there is none).</summary>
    /// <param name="args">Command-line arguments: <c>--approver approve|reject</c> (default approve) and <c>--json</c>.</param>
    /// <param name="output">Where text goes.</param>
    /// <param name="mode">The run mode. Tests pass it explicitly.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    public static async Task<int> RunAsync(string[] args, TextWriter output, SampleMode mode, CancellationToken cancellationToken = default)
        => (await RunWithResultAsync(args, output, mode, cancellationToken)).ExitCode;

    /// <summary>Same as <see cref="RunAsync"/> and also returns what the run produced (null when real mode was refused).</summary>
    public static async Task<(int ExitCode, GovernedResult? Result)> RunWithResultAsync(
        string[] args, TextWriter output, SampleMode mode, CancellationToken cancellationToken = default)
    {
        var console = new SampleConsole(args, output);
        console.Banner("Governed tools: hooks, approvals and budgets", mode);
        if (mode.IsReal)
        {
            console.Line("This example has no real mode: its point is that the same governance decisions come out every time,");
            console.Line("which needs the scripted model. To try the controls with a real model, register your own chat client");
            console.Line("(see the README, \"Use a real model\"). Nothing was started.");
            return (2, null);
        }

        var reject = args.SkipWhile(a => a != "--approver").Skip(1).FirstOrDefault() == "reject";
        var runs = new Dictionary<string, IReadOnlyList<AgentRunEvent>>(StringComparer.Ordinal);
        var notes = new Dictionary<string, string>(StringComparer.Ordinal);
        var mcpDll = Path.Combine(AppContext.BaseDirectory, "Lari.Samples.GovernedTools.McpServer.dll");
        var host = await GovernedHost.CreateAsync(mcpServerArguments: $"\"{mcpDll}\"", cancellationToken: cancellationToken);
        await using var _ = host;
        var tenant = SampleHostDefaults.TenantId;

        console.Step("Tools and their risk");
        var descriptors = host.Agent.Tools;
        console.Table(
            "tools",
            ["tool", "risk", "approval", "permission"],
            descriptors.OrderBy(tool => tool.Risk).ThenBy(tool => tool.Name, StringComparer.Ordinal).Select(tool => (IReadOnlyList<string>)
            [
                tool.Name, tool.Risk.ToString(), tool.EffectiveRequiresApproval ? "yes" : "no",
                tool.RequiredPermissions.Count == 0 ? "-" : string.Join(",", tool.RequiredPermissions)
            ]).ToList());

        console.Step("Read-only and write tools run at once");
        var matrix = await host.RunAsync(Identities.Operator, $"{ScenarioScript.Tags.Matrix} check order ORD-1001", cancellationToken);
        runs["matrix"] = matrix;
        Describe(console, matrix);
        console.Line($"tools that ran: {string.Join(", ", host.Tools.Log)}");

        console.Step($"Destructive tool: approval ({(reject ? "rejected" : "approved")} by {Identities.Approver})");
        var refund = await host.RunAsync(Identities.Operator, $"{ScenarioScript.Tags.Refund} refund order ORD-1001", cancellationToken);
        runs["refund-paused"] = refund;
        Describe(console, refund);
        var approval = refund.Single(e => e.Type == AgentRunEventType.ApprovalRequested);
        console.Line($"approval requested: {Arguments(approval)}");
        console.Line($"refund_order has run {host.Tools.Count("refund_order")} time(s) so far");
        var refundCall = GovernedHost.ToolCallIdOf(approval);
        if (reject)
        {
            await host.Runtime.RejectToolAsync(approval.RunId, tenant, refundCall, "not covered by the policy", Identities.Approver, cancellationToken);
        }
        else
        {
            await host.Runtime.ApproveToolAsync(approval.RunId, tenant, refundCall, Identities.Approver, cancellationToken);
        }

        var resumed = await host.ResumeAsync(approval.RunId, cancellationToken);
        runs["refund-resumed"] = resumed;
        Describe(console, resumed);
        console.Line($"refund_order has run {host.Tools.Count("refund_order")} time(s) after the decision");
        notes["refundDecisionReplay"] = await TryAsync(
            () => host.Runtime.ApproveToolAsync(approval.RunId, tenant, refundCall, Identities.Approver, cancellationToken));
        console.Line($"the same decision again: {notes["refundDecisionReplay"]}");

        console.Step("Privileged tool: the requester cannot approve it");
        var rotate = await host.RunAsync(Identities.Operator, $"{ScenarioScript.Tags.Rotate} rotate the reporting key", cancellationToken);
        runs["rotate-paused"] = rotate;
        Describe(console, rotate);
        var rotateApproval = rotate.Single(e => e.Type == AgentRunEventType.ApprovalRequested);
        var rotateCall = GovernedHost.ToolCallIdOf(rotateApproval);
        notes["requesterApproves"] = await TryAsync(
            () => host.Runtime.ApproveToolAsync(rotateApproval.RunId, tenant, rotateCall, Identities.Operator, cancellationToken));
        console.Line($"{Identities.Operator} (the requester) approves: {notes["requesterApproves"]}");
        console.Line($"rotate_api_key has run {host.Tools.Count("rotate_api_key")} time(s) so far");
        await host.Runtime.ApproveToolAsync(rotateApproval.RunId, tenant, rotateCall, Identities.Approver, cancellationToken);
        var rotated = await host.ResumeAsync(rotateApproval.RunId, cancellationToken);
        runs["rotate-resumed"] = rotated;
        console.Line($"{Identities.Approver} approves: rotate_api_key has run {host.Tools.Count("rotate_api_key")} time(s)");
        console.Line("(the check is in the runtime: ApproveToolAsync needs the approver's identity and refuses the requester)");

        console.Step("A caller without the permission");
        var denied = await host.RunAsync(Identities.Analyst, $"{ScenarioScript.Tags.Denied} rotate the reporting key", cancellationToken);
        runs["denied"] = denied;
        Describe(console, denied);
        console.Line($"rotate_api_key has run {host.Tools.Count("rotate_api_key")} time(s) in total (the denied call did not run)");

        console.Step("Access profiles: who may do what");
        var accessRows = new List<IReadOnlyList<string>>();
        foreach (var user in new[] { Identities.Operator, Identities.Approver, Identities.Analyst, Identities.Viewer })
        {
            var access = await host.AccessOfAsync(user, cancellationToken);
            accessRows.Add([
                user,
                access is null ? "(no access)" : string.Join(", ", access.Roles.Count == 0 ? ["custom profile"] : access.Roles),
                access is null ? "-" : access.Holds(LariPermissions.ToolsExecute) ? "yes" : "no",
                access is null ? "-" : access.Holds(LariPermissions.ToolsPrivileged) ? "yes" : "no"]);
        }

        console.Table("access", ["User", "Built-in role", "tools.execute", "tools.privileged"], accessRows);
        var viewerDenied = await host.RunAsync(Identities.Viewer, $"{ScenarioScript.Tags.Denied} rotate the staging key", cancellationToken);
        runs["viewer-denied"] = viewerDenied;
        Describe(console, viewerDenied);
        console.Line($"The built-in viewer profile runs no tool: rotate_api_key has run {host.Tools.Count("rotate_api_key")} time(s) in total.");

        console.Step("Hooks");
        var hooks = host.Provider.GetRequiredService<IHookService>();
        var notifiedByRefund = host.Tools.Count("notify_finance");
        console.Line($"agent hook 'finance-after-refund' ({GovernedHost.RefundHookCondition}):");
        console.Line($"  notify_finance ran {notifiedByRefund} time(s); the matrix run did not trigger it");
        console.Line("  (a rejected call also ends with ToolCallCompleted, so the condition leaves out the rejection message)");
        hooks.RegisterGlobalHook(new AgentHookDefinition(
            "audit-on-complete",
            AgentRunEventType.RunCompleted,
            new HookAction(HookActionType.ExecuteTool, "audit_log", new Dictionary<string, object> { ["message"] = "a run completed" }),
            Condition: "type == 'RunCompleted'"));
        var auditBefore = host.Tools.Count("audit_log");
        runs["matrix-again"] = await host.RunAsync(Identities.Operator, $"{ScenarioScript.Tags.Matrix} check order ORD-1001 again", cancellationToken);
        console.Line($"global hook 'audit-on-complete': audit_log ran {host.Tools.Count("audit_log") - auditBefore} time(s) in one more run; notify_finance still {host.Tools.Count("notify_finance")}");
        notes["badCondition"] = await TryAsync(() =>
        {
            hooks.RegisterGlobalHook(new AgentHookDefinition(
                "broken", AgentRunEventType.RunCompleted,
                new HookAction(HookActionType.ExecuteTool, "audit_log"), Condition: "tool = 'refund_order'"));
            return Task.CompletedTask;
        });
        console.Line($"a condition outside the grammar: {notes["badCondition"]}");
        console.Line("command hooks (BashCommand, Script) stay off: the allowlist is empty by default");

        console.Step("Placeholders");
        var phRun = await host.RunAsync(Identities.Operator, $"{ScenarioScript.Tags.Placeholders} tell me about ${{{{company}}}} and ${{{{tenantId}}}}", cancellationToken);
        runs["placeholders"] = phRun;
        var phRequests = host.Chat.Requests.Where(r => r.LastUserText.StartsWith(ScenarioScript.Tags.Placeholders, StringComparison.Ordinal)).ToList();
        var system = phRequests[0].Messages.First(m => m.Role == ChatRole.System).Text;
        console.Line($"system prompt as sent : {system}");
        console.Line($"user input as sent    : {phRequests[0].LastUserText}");
        console.Line($"tool result as sent   : {phRequests[1].LastToolResultText}");
        notes["placeholderSystem"] = system;
        notes["placeholderUser"] = phRequests[0].LastUserText;
        notes["placeholderTool"] = phRequests[1].LastToolResultText;
        console.Line("operator placeholders expand in the system prompt only; user text and tool output stay literal");

        console.Step("Budget");
        await RunBudgetAsync(host, console, runs, notes, cancellationToken);

        console.Step("Managed API tool and MCP server");
        await RunManagedAsync(host, console, runs, notes, cancellationToken);

        console.WriteResults();
        return (0, new GovernedResult(host, runs, notes));
    }

    private static async Task RunBudgetAsync(
        GovernedHost host,
        SampleConsole console,
        Dictionary<string, IReadOnlyList<AgentRunEvent>> runs,
        Dictionary<string, string> notes,
        CancellationToken cancellationToken)
    {
        var store = host.Provider.GetRequiredService<IBudgetStore>();
        await store.UpsertAsync(
            new LariBudget(Guid.Parse("00000000-0000-0000-0000-00000000b001"), SampleHostDefaults.TenantId, Identities.BudgetUser,
                BudgetLimitType.Tokens, Limit: BudgetTokens, Period: BudgetPeriod.Lifetime, AlertThreshold: 0.3m,
                MaxTokensTotal: BudgetTokens),
            cancellationToken);
        console.Line($"a token budget of {BudgetTokens} for {Identities.BudgetUser}, alert at 30%");
        var budgets = host.Provider.GetRequiredService<IBudgetService>();
        var agentId = host.Agent.Id.Value.ToString();
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var before = host.Chat.Requests.Count;
            var events = await host.RunAsync(Identities.BudgetUser, $"{ScenarioScript.Tags.Budget} check the orders, attempt {attempt}", cancellationToken);
            runs[$"budget-{attempt}"] = events;
            var modelCalls = host.Chat.Requests.Count - before;
            // The usage ledger is written a moment after a call ends; wait until it holds what the run reported.
            var reported = events.Where(e => e.Type == AgentRunEventType.UsageRecorded).Sum(TokensOf);
            decimal usage;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                while ((usage = (await budgets.GetStatusAsync(SampleHostDefaults.TenantId, Identities.BudgetUser, agentId, timeout.Token)).CurrentUsage) < reported)
                {
                    await Task.Delay(5, timeout.Token);
                }
            }

            console.Line($"attempt {attempt}: {modelCalls} model call(s), events: {string.Join(" ", events.Where(IsBudgetRelevant).Select(e => e.Type.ToString()))}");
            console.Line($"           tokens recorded for the user: {usage} of {BudgetTokens}");
            if (events.Any(e => e.Type == AgentRunEventType.BudgetExceeded))
            {
                console.Line($"           {modelCalls} call(s) reached the model; the next one was refused before it was sent");
            }
            notes[$"budget-{attempt}-calls"] = modelCalls.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    private static long TokensOf(AgentRunEvent usage)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(usage.Data));
        return document.RootElement.GetProperty("Tokens").GetProperty("TotalProcessedTokens").GetInt64();
    }

    /// <summary>The token limit of the budget demonstration.</summary>
    public const int BudgetTokens = 450;

    private static bool IsBudgetRelevant(AgentRunEvent e)
        => e.Type is AgentRunEventType.BudgetAlert or AgentRunEventType.BudgetExceeded or AgentRunEventType.RunCompleted
            or AgentRunEventType.ModelRequestStarted;

    private static async Task RunManagedAsync(
        GovernedHost host,
        SampleConsole console,
        Dictionary<string, IReadOnlyList<AgentRunEvent>> runs,
        Dictionary<string, string> notes,
        CancellationToken cancellationToken)
    {
        var tenant = SampleHostDefaults.TenantId;
        var integrations = host.Provider.GetRequiredService<IIntegrationManagementService>();

        var apiTool = await integrations.CreateApiToolAsync(
            tenant,
            new SaveApiToolCommand(
                "Orders API", "Looks up an order in a synthetic service.", "GET",
                "https://orders.example.test/api/orders/{{orderId}}", null, "application/json",
                new Dictionary<string, string> { ["Authorization"] = "Bearer ${{secret:orders-api-key}}" },
                [new ApiToolParameter("orderId", "The order id", "string", true)],
                true, ToolRisk.ReadOnly, false, [], []),
            cancellationToken);
        host.Names.ApiTool = apiTool.ExposedName;
        var masked = ApiToolHeaderMasking.MaskHeaders(apiTool).Headers["Authorization"];
        console.Line($"managed API tool '{apiTool.Name}': header Authorization = {masked}");
        notes["apiHeaderMasked"] = masked;

        var server = await integrations.CreateMcpServerAsync(
            tenant,
            new SaveMcpServerCommand("Warehouse", "dotnet", host.Names.McpArguments, null, true),
            cancellationToken);
        McpServerRecord? discovered = null;
        try
        {
            discovered = await integrations.DiscoverMcpToolsAsync(server.Id, tenant, cancellationToken);
        }
        catch (Exception exception)
        {
            console.Line($"MCP discovery failed ({exception.GetType().Name}); the MCP part is skipped.");
            notes["mcpDiscovery"] = "failed";
        }

        ManagedMcpTool? reviewed = null;
        if (discovered is not null)
        {
            console.Line("MCP tools right after discovery:");
            console.Table(
                "mcpDiscovered",
                ["tool", "enabled", "risk", "approval"],
                discovered.Tools.OrderBy(t => t.SourceName, StringComparer.Ordinal).Select(t => (IReadOnlyList<string>)
                    [t.SourceName, t.IsEnabled ? "yes" : "no", t.Risk.ToString(), t.RequiresApproval ? "yes" : "no"]).ToList());
            var stock = discovered.Tools.Single(t => t.SourceName == "get_warehouse_stock");
            var updated = await integrations.UpdateMcpToolAsync(
                server.Id, stock.ExposedName, tenant, new UpdateManagedMcpToolCommand(true, ToolRisk.Write, false, [], []), cancellationToken);
            reviewed = updated!.Tools.Single(t => t.SourceName == "get_warehouse_stock");
            console.Line($"reviewed: get_warehouse_stock is now enabled with risk {reviewed.Risk} and no approval; reserve_stock stays disabled");
            host.Names.McpTool = reviewed.ExposedName;
        }

        var tools = host.Agent.Tools.ToList();
        tools.Add(ManagedToolRegistry.ToDescriptor(apiTool));
        if (reviewed is not null)
        {
            tools.Add(ManagedToolRegistry.ToDescriptor(reviewed));
        }

        var agent = host.Agent with { Tools = tools };
        await host.UpdateAgentAsync(agent, cancellationToken);
        var before = host.Chat.Requests.Count;
        var events = await host.RunAsync(Identities.Operator, $"{ScenarioScript.Tags.Managed} check order and stock", cancellationToken);
        runs["managed"] = events;
        var requests = host.Chat.Requests.Skip(before).ToList();
        console.Line($"API tool result as the model saw it: {Summarise(requests[1].LastToolResultText)}");
        console.Line($"the fake orders handler received: {string.Join("; ", host.Handler.Requests)}");
        notes["apiResult"] = requests[1].LastToolResultText;
        if (reviewed is not null && requests.Count > 2)
        {
            console.Line($"MCP tool result as the model saw it: {requests[2].LastToolResultText}");
            notes["mcpResult"] = requests[2].LastToolResultText;
        }
    }

    private static string Summarise(string toolResult)
    {
        using var document = JsonDocument.Parse(toolResult);
        var root = document.RootElement;
        return $"status {root.GetProperty("status").GetInt32()}, body {root.GetProperty("body").GetString()}";
    }

    private static void Describe(SampleConsole console, IReadOnlyList<AgentRunEvent> events)
    {
        foreach (var evt in events)
        {
            if (evt.Type is AgentRunEventType.ToolCallRequested or AgentRunEventType.ApprovalRequested or AgentRunEventType.ToolAuthorizationDenied
                or AgentRunEventType.ToolCallCompleted or AgentRunEventType.RunCompleted or AgentRunEventType.RunFailed
                or AgentRunEventType.BudgetExceeded or AgentRunEventType.BudgetAlert)
            {
                console.Line($"  {evt.Type}: {evt.Message}");
            }
        }
    }

    private static string Arguments(AgentRunEvent approval)
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(approval.Data));
        return document.RootElement.GetProperty("arguments").GetRawText();
    }

    private static async Task<string> TryAsync(Func<Task> action)
    {
        try
        {
            await action();
            return "accepted";
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException)
        {
            return $"refused ({exception.GetType().Name}: {exception.Message.Split('\n')[0]})";
        }
    }
}

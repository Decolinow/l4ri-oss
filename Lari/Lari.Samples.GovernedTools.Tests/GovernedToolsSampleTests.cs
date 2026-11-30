using Lari.AI.Core.Runs.Domain;
using Lari.Samples.Common;
using Lari.Samples.GovernedTools;

namespace Lari.Samples.GovernedTools.Tests;

/// <summary>Runs the whole offline scenario once (approver approves); the facts below assert parts of it.</summary>
public sealed class ApprovedRunFixture : IAsyncLifetime
{
    public string Output { get; private set; } = string.Empty;

    public int ExitCode { get; private set; } = -1;

    public GovernedResult Result { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        var writer = new StringWriter();
        var (exit, result) = await GovernedToolsApp.RunWithResultAsync([], writer, SampleMode.Offline);
        ExitCode = exit;
        Output = writer.ToString();
        Result = result!;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public sealed class GovernedToolsSampleTests(ApprovedRunFixture run) : IClassFixture<ApprovedRunFixture>
{
    private GovernedResult Result => run.Result;

    private static IEnumerable<AgentRunEvent> Of(IReadOnlyList<AgentRunEvent> events, AgentRunEventType type)
        => events.Where(e => e.Type == type);

    [Fact(Timeout = 120000)]
    public void The_offline_run_prints_the_risk_table_and_the_stable_lines()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.Equal(0, run.ExitCode);
        Assert.Contains("Mode: offline", run.Output);
        Assert.Contains("lookup_order    ReadOnly     no        -", run.Output);
        Assert.Contains("add_note        Write        no        sample.notes.write", run.Output);
        Assert.Contains("refund_order    Destructive  yes       -", run.Output);
        Assert.Contains("rotate_api_key  Privileged   yes       lari.tools.privileged", run.Output);
        Assert.Contains("tools that ran: lookup_order:ORD-1001, add_note:ORD-1001", run.Output);
    }

    [Fact(Timeout = 120000)]
    public void Refund_pauses_the_run_with_one_approval_event_that_carries_the_arguments_and_runs_only_after_the_decision()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var paused = Result.Runs["refund-paused"];
        var approval = Assert.Single(Of(paused, AgentRunEventType.ApprovalRequested));
        Assert.Contains("orderId", System.Text.Json.JsonSerializer.Serialize(approval.Data));
        Assert.Contains("refund_order has run 0 time(s) so far", run.Output);
        Assert.Contains("refund_order has run 1 time(s) after the decision", run.Output);
        Assert.Equal(AgentRunEventType.RunCompleted, Result.Runs["refund-resumed"][^1].Type);
        Assert.Equal(1, Result.Host.Tools.Count("refund_order"));
    }

    [Fact(Timeout = 120000)]
    public void The_same_decision_cannot_be_replayed()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.Contains("is not awaiting a decision", Result.Notes["refundDecisionReplay"]);
        Assert.Equal(1, Result.Host.Tools.Count("refund_order"));
    }

    [Fact(Timeout = 180000)]
    public async Task A_rejection_returns_a_rejection_to_the_model_and_the_tool_never_runs()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var writer = new StringWriter();
        var (exit, result) = await GovernedToolsApp.RunWithResultAsync(
            ["--approver", "reject"], writer, SampleMode.Offline, TestContext.Current.CancellationToken);

        Assert.Equal(0, exit);
        Assert.Equal(0, result!.Host.Tools.Count("refund_order"));
        Assert.Contains("was rejected by the reviewer: not covered by the policy", writer.ToString());
        Assert.Equal(AgentRunEventType.RunCompleted, result.Runs["refund-resumed"][^1].Type);
        // The hook condition leaves out the rejection message: nobody is notified of a refund that did not happen.
        Assert.Equal(0, result.Host.Tools.Count("notify_finance"));
        Assert.Contains("refund_order has run 0 time(s) after the decision", writer.ToString());
    }

    [Fact(Timeout = 120000)]
    public void The_requester_cannot_approve_a_privileged_call_and_a_second_identity_can()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.Contains("privileged and cannot be approved by the user who requested the run", Result.Notes["requesterApproves"]);
        Assert.Contains("rotate_api_key has run 0 time(s) so far", run.Output);
        Assert.Equal(1, Result.Host.Tools.Count("rotate_api_key"));
        Assert.Equal(AgentRunEventType.RunCompleted, Result.Runs["rotate-resumed"][^1].Type);
    }

    [Fact(Timeout = 120000)]
    public void A_caller_without_the_permission_is_denied_and_the_tool_does_not_run()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.Single(Of(Result.Runs["denied"], AgentRunEventType.ToolAuthorizationDenied));
        Assert.DoesNotContain(Result.Runs["denied"], e => e.Type == AgentRunEventType.ApprovalRequested);
        // One run of rotate_api_key in total: the approved one.
        Assert.Equal(1, Result.Host.Tools.Count("rotate_api_key"));
    }

    [Fact(Timeout = 120000)]
    public void Hooks_fire_on_their_condition_only_and_an_invalid_condition_is_refused_at_registration()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.Equal(1, Result.Host.Tools.Count("notify_finance"));
        // The global hook was registered after the first runs: one extra run triggered it once, and it fires on every later completed run.
        Assert.Contains("audit_log ran 1 time(s) in one more run; notify_finance still 1", run.Output);
        Assert.True(Result.Host.Tools.Count("audit_log") >= 1);
        Assert.Contains("ArgumentException", Result.Notes["badCondition"]);
        Assert.Contains("invalid condition", Result.Notes["badCondition"]);
    }

    [Fact(Timeout = 120000)]
    public void A_placeholder_in_user_input_and_in_a_tool_result_is_not_expanded_but_the_system_prompt_one_is()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.Contains("for Example Co in tenant sample-tenant", Result.Notes["placeholderSystem"]);
        Assert.Contains("Approval granted for this call: false", Result.Notes["placeholderSystem"]);
        Assert.Contains("${{company}}", Result.Notes["placeholderUser"]);
        Assert.Contains("${{company}}", Result.Notes["placeholderTool"]);
        Assert.DoesNotContain("Example Co", Result.Notes["placeholderUser"]);
        Assert.DoesNotContain("Example Co", Result.Notes["placeholderTool"]);
    }

    [Fact(Timeout = 120000)]
    public void The_budget_run_alerts_then_stops_and_no_model_call_is_made_after_the_limit()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.Equal(AgentRunEventType.RunCompleted, Result.Runs["budget-1"][^1].Type);
        var second = Result.Runs["budget-2"];
        var types = second.Select(e => e.Type).ToList();
        Assert.Contains(AgentRunEventType.BudgetAlert, types);
        Assert.Contains(AgentRunEventType.BudgetExceeded, types);
        Assert.True(types.IndexOf(AgentRunEventType.BudgetAlert) < types.IndexOf(AgentRunEventType.BudgetExceeded));
        Assert.Equal(AgentRunEventType.BudgetExceeded, types[^1]);
        // The script has three model calls; only two reached the model before the budget stopped the run.
        Assert.Equal("3", Result.Notes["budget-1-calls"]);
        Assert.Equal("2", Result.Notes["budget-2-calls"]);
        Assert.DoesNotContain(second, e => e.Type == AgentRunEventType.RunCompleted);
    }

    [Fact(Timeout = 120000)]
    public void The_managed_api_tool_reaches_the_fake_handler_with_its_secret_and_the_output_never_shows_the_secret()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.Contains("GET /api/orders/ORD-1001", Result.Host.Handler.Requests);
        Assert.Equal($"Bearer {GovernedHost.OrdersApiKey}", Result.Host.Handler.LastAuthorization);
        Assert.DoesNotContain(GovernedHost.OrdersApiKey, run.Output);
        Assert.DoesNotContain("orders-api-key", run.Output.Replace("secret:orders-api-key", string.Empty));
        Assert.StartsWith("*", Result.Notes["apiHeaderMasked"]);
        Assert.Contains("status 200", run.Output);
    }

    [Fact(Timeout = 120000)]
    public void The_mcp_tools_start_disabled_and_approval_required_until_the_sample_reviews_one()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        if (Result.Notes.TryGetValue("mcpDiscovery", out var state) && state == "failed")
        {
            Assert.Skip("The MCP server process could not be started on this machine.");
        }

        Assert.Contains("get_warehouse_stock  no       Privileged  yes", run.Output);
        Assert.Contains("reserve_stock        no       Privileged  yes", run.Output);
        Assert.Contains("reviewed: get_warehouse_stock is now enabled with risk Write and no approval; reserve_stock stays disabled", run.Output);
        Assert.Contains("12 units in stock", Result.Notes["mcpResult"]);
    }

    [Fact(Timeout = 120000)]
    public void No_secret_or_tool_argument_is_printed_beyond_the_approval_view()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.DoesNotContain("synthetic-orders-key", run.Output);
        // The arguments appear once per approval request, which is what the approver needs to see.
        Assert.Single(run.Output.Split('\n'), line => line.StartsWith("approval requested: {", StringComparison.Ordinal));
    }

    /// <summary>
    /// The fixture holds the first run; one more run is compared with it. A whole scenario starts an MCP server process
    /// (<c>dotnet</c> and the server library), so the bound is far above the normal 2 to 4 s: on a machine that is busy
    /// (the first run of the solution pulls container images while 75 test assemblies run) it takes ten times as long.
    /// </summary>
    [Fact(Timeout = 180000)]
    public async Task Two_offline_runs_print_the_same_lines()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var second = new StringWriter();
        await GovernedToolsApp.RunAsync([], second, SampleMode.Offline, TestContext.Current.CancellationToken);

        if (run.Output.Contains("MCP discovery failed", StringComparison.Ordinal)
            || second.ToString().Contains("MCP discovery failed", StringComparison.Ordinal))
        {
            Assert.Skip("The MCP server process could not be started on this machine in one of the two runs.");
        }

        Assert.Equal(run.Output, second.ToString());
    }

    [Fact(Timeout = 120000)]
    public async Task Real_mode_is_refused_because_the_example_needs_the_scripted_model()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var writer = new StringWriter();
        var exit = await GovernedToolsApp.RunAsync([], writer, SampleMode.Parse("real", null), TestContext.Current.CancellationToken);

        Assert.Equal(2, exit);
        Assert.Contains("has no real mode", writer.ToString());
        Assert.DoesNotContain("Step 1", writer.ToString());
    }

    [Fact(Timeout = 120000)]
    public async Task The_built_in_viewer_profile_may_start_runs_but_not_run_tools_and_the_custom_profiles_hold_what_the_sample_gave_them()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await GovernedHost.CreateAsync(cancellationToken: ct);

        var viewer = await host.AccessOfAsync(Identities.Viewer, ct);
        var analyst = await host.AccessOfAsync(Identities.Analyst, ct);
        var operatorAccess = await host.AccessOfAsync(Identities.Operator, ct);
        var unknown = await host.AccessOfAsync("nobody", ct);

        Assert.NotNull(viewer);
        Assert.Contains(Lari.AI.Core.Identity.Domain.BuiltInAccessProfiles.ViewerId, viewer.ProfileIds);
        Assert.True(viewer.Holds(Lari.AI.Core.Identity.Domain.LariPermissions.RunsExecute));
        Assert.False(viewer.Holds(Lari.AI.Core.Identity.Domain.LariPermissions.ToolsExecute));
        Assert.False(viewer.Holds(Lari.AI.Core.Identity.Domain.LariPermissions.ToolsPrivileged));
        Assert.NotNull(analyst);
        Assert.False(analyst.Holds(Lari.AI.Core.Identity.Domain.LariPermissions.ToolsExecute));
        Assert.NotNull(operatorAccess);
        Assert.True(operatorAccess.Holds(Lari.AI.Core.Identity.Domain.LariPermissions.ToolsPrivileged));
        Assert.Null(unknown);

        var events = await host.RunAsync(Identities.Viewer, $"{ScenarioScript.Tags.Denied} rotate the staging key", ct);
        Assert.Single(Of(events, AgentRunEventType.ToolAuthorizationDenied));
        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.ApprovalRequested);
        Assert.Equal(0, host.Tools.Count("rotate_api_key"));
        Assert.Single(Of(Result.Runs["viewer-denied"], AgentRunEventType.ToolAuthorizationDenied));
        Assert.Contains("== Step 6: Access profiles: who may do what", run.Output);
        Assert.Contains("viewer-1    Viewer", run.Output);
    }
}

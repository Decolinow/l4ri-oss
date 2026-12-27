using Lari.AI.Core.Runs.Domain;
using Lari.Samples.AgentTeam;
using Lari.Samples.Common;

namespace Lari.Samples.AgentTeam.Tests;

/// <summary>Runs the whole offline scenario once; the facts below assert parts of it.</summary>
public sealed class TeamRunFixture : IAsyncLifetime
{
    public string Output { get; private set; } = string.Empty;

    public int ExitCode { get; private set; } = -1;

    public TeamResult Result { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        var writer = new StringWriter();
        var (exit, result) = await AgentTeamApp.RunWithResultAsync([], writer, SampleMode.Offline);
        ExitCode = exit;
        Output = writer.ToString();
        Result = result!;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public sealed class AgentTeamSampleTests(TeamRunFixture run) : IClassFixture<TeamRunFixture>
{
    private TeamResult Result => run.Result;

    [Fact(Timeout = 120000)]
    public void The_offline_run_prints_the_delegation_tree_with_the_orchestrator_as_root_and_stable_labels()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.Equal(0, run.ExitCode);
        Assert.Contains("Mode: offline", run.Output);
        Assert.Contains("  run-1 DefaultAgent (root)", run.Output);
        Assert.Contains("    run-2 triage (parent run-1, root run-1)", run.Output);
        Assert.Contains("      run-3 billing (parent run-2, root run-1)", run.Output);
        Assert.Contains("      run-4 shipping (parent run-2, root run-1)", run.Output);
        Assert.Contains("every child run carries the root run id: yes", run.Output);
        Assert.Contains("tools that ran: get_invoice:INV-7, issue_credit:INV-7, track_parcel:PARCEL-9", run.Output);
    }

    [Fact(Timeout = 120000)]
    public void A_copy_is_continued_without_running_its_tool_again()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.Equal("track_parcel:PARCEL-9", Result.Notes["researchTools"]);
        Assert.Equal("researcher,researcher,researcher", Result.Notes["researchTree"]);
    }

    [Fact(Timeout = 120000)]
    public void Delegation_events_carry_the_root_and_parent_run_ids()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var tree = Result.Tree;
        var root = tree[0].RunId;
        var natives = tree.Where(e => e.Type == AgentRunEventType.RunStarted && e.SourceRunId is null).ToList();
        Assert.Equal(4, natives.Count);
        Assert.All(natives.Skip(1), e =>
        {
            Assert.Equal(root, e.RootRunId);
            Assert.NotNull(e.ParentRunId);
        });
        Assert.Equal(3, tree.Count(e => e.Type == AgentRunEventType.DelegationStarted && e.SourceRunId is null));
        Assert.Equal(3, tree.Count(e => e.Type == AgentRunEventType.DelegationCompleted && e.SourceRunId is null));
    }

    [Fact(Timeout = 120000)]
    public void The_orchestrator_is_created_once_and_repeated_initialization_does_not_duplicate_it()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.Equal("1", Result.Notes["orchestrators"]);
        Assert.Contains("built-in orchestrators after initializing twice: 1", run.Output);
    }

    [Fact(Timeout = 120000)]
    public void A_target_outside_the_list_a_self_delegation_and_a_cycle_are_refused_and_the_parent_continues()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.Contains("rejected: would create a delegation cycle.", Result.Notes["refusal-solo"]);
        Assert.Contains("Tool 'delegate_to_billing' is not enabled for agent 'loner' in this run.", Result.Notes["refusal-loner"]);
        Assert.Contains("rejected: would create a delegation cycle.", Result.Notes["refusal-ping"]);
        Assert.Equal("RunCompleted", Result.Notes["refusal-solo-parent"]);
        Assert.Equal("RunCompleted", Result.Notes["refusal-loner-parent"]);
        Assert.Equal("RunCompleted", Result.Notes["refusal-ping-parent"]);
    }

    [Fact(Timeout = 120000)]
    public void A_depth_limit_of_one_refuses_the_second_level()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.Equal("DefaultAgent,triage", Result.Notes["depthTree"]);
        Assert.Contains("maximum delegation depth (1) exceeded", Result.Notes["depth"]);
        Assert.Contains("  tools that ran: none", run.Output);
    }

    [Fact(Timeout = 120000)]
    public void A_child_limit_of_one_refuses_the_second_child()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.Equal("DefaultAgent,triage,billing", Result.Notes["childrenTree"]);
        Assert.Contains("max child agents (1) reached", Result.Notes["children"]);
    }

    [Fact(Timeout = 120000)]
    public void A_user_without_access_to_billing_sees_no_billing_entry_and_no_delegate_to_billing_tool()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.Equal("delegate_to_billing,delegate_to_shipping", Result.Notes["staffDelegationTools"]);
        Assert.Equal("delegate_to_shipping", Result.Notes["visitorDelegationTools"]);
        Assert.Contains("is not enabled for agent 'triage'", Result.Notes["visitorBilling"]);
        // The routing context and the prompts of that run never list billing as an agent to choose.
        Assert.Equal("False", Result.Notes["visitorOrchestratorMentionsBilling"]);
    }

    [Fact(Timeout = 120000)]
    public void A_skill_read_adds_its_tools_on_the_next_turn_only_and_an_unauthorized_tool_stays_refused()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var calls = Result.Notes["billingOffered"].Split('\n');
        Assert.True(calls.Length >= 5);
        Assert.All(calls.Take(3), call => Assert.DoesNotContain("issue_credit", call));
        Assert.All(calls.Skip(3), call => Assert.Contains("issue_credit", call));
        Assert.All(calls, call => Assert.DoesNotContain("delete_invoice", call));
        Assert.DoesNotContain("delete_invoice", string.Join(",", Result.Host.Tools.Log));
        Assert.Contains("issue_credit:INV-7", Result.Host.Tools.Log);
    }

    [Fact(Timeout = 120000)]
    public void The_skill_tools_are_appended_after_the_tools_already_offered_so_the_prompt_prefix_stays_stable()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        // The order the runtime sent, not the sorted display: every later call keeps the earlier list in place and adds issue_credit last.
        var sent = Result.Host.Snapshots.OrderedSnapshots.Where(tools => tools.Contains("read_skill") && tools.Contains("get_invoice")).ToList();
        var before = sent.First(tools => !tools.Contains("issue_credit"));
        var after = sent.First(tools => tools.Contains("issue_credit"));

        Assert.Equal(before, after.Take(before.Count));
        Assert.Equal(["issue_credit"], after.Skip(before.Count));
        Assert.Equal("yes", Result.Notes["billingAppendOnly"]);
        Assert.Contains("keeps the tools of call 3 in place and appends issue_credit at the end: yes", run.Output);
    }

    [Fact(Timeout = 120000)]
    public void The_nested_prompt_reference_expands_and_a_prompt_cycle_fails_the_run_with_a_clear_message()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var system = Result.Notes["triageSystem"];
        Assert.Contains("Ground every answer in the evidence you were given.", system);
        Assert.Contains("Do not invent facts.", system);
        Assert.DoesNotContain("${{prompt:", system);
        Assert.Contains("- team.triage-rubric: Use when a request must be split between billing and shipping.", system);
        Assert.Contains("RunFailed: Prompt expansion cycle detected at 'team.loop-a'.", Result.Notes["prompt-cycle"]);
    }

    [Fact(Timeout = 120000)]
    public void The_first_level_catalog_lists_triage_only()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var entries = Result.Notes["catalog"].Split('\n');
        var entry = Assert.Single(entries);
        // The formatter joins the name and the description with an em dash.
        Assert.Contains("triage — Splits a request", entry);
        // billing and shipping are triage's children, so they are not first-level agents (they appear only in triage's description).
        Assert.DoesNotContain(entries, e => e.StartsWith("- billing", StringComparison.Ordinal) || e.StartsWith("- shipping", StringComparison.Ordinal));
    }

    [Fact(Timeout = 120000)]
    public async Task Real_mode_is_refused_without_the_cost_confirmation_and_starts_nothing()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var writer = new StringWriter();
        var exit = await AgentTeamApp.RunAsync(
            [], writer, SampleMode.Parse("real", null), _ => "set-but-never-used", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, exit);
        Assert.Contains("Set LARI_SAMPLE_CONFIRM_COST=1 to confirm the cost and run.", writer.ToString());
        Assert.DoesNotContain("Step 1", writer.ToString());
    }

    [Fact(Timeout = 120000)]
    public async Task Real_mode_with_the_confirmation_names_the_variables_it_needs_and_starts_nothing_without_them()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var writer = new StringWriter();
        var exit = await AgentTeamApp.RunAsync(
            [], writer, SampleMode.Parse("real", "1"), _ => null, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, exit);
        Assert.Contains("OPENROUTER_API_KEY", writer.ToString());
        Assert.Contains("LARI_SAMPLE_MODEL", writer.ToString());
        Assert.Contains("Nothing was started.", writer.ToString());
        Assert.DoesNotContain("Step 1", writer.ToString());
    }
}

public sealed class AgentTeamDeterminismTests
{
    [Fact(Timeout = 120000)]
    public async Task Two_offline_runs_print_the_same_lines()
    {
        var first = new StringWriter();
        var second = new StringWriter();
        await AgentTeamApp.RunAsync([], first, SampleMode.Offline, cancellationToken: TestContext.Current.CancellationToken);
        await AgentTeamApp.RunAsync([], second, SampleMode.Offline, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(first.ToString(), second.ToString());
    }
}

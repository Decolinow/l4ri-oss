using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.Samples.CliWorkspace;

[assembly: CollectionBehavior(CollectionBehavior.CollectionPerAssembly)]

namespace Lari.Samples.CliWorkspace.Tests;

/// <summary>
/// Runs the whole example once (and once more, to compare the text), with the fake CLI that is built as part of the solution
/// and copied next to this assembly. The scenarios start real processes and loopback listeners, so they run once and every
/// test asserts on the shared result.
/// </summary>
public sealed class CliWorkspaceFixture : IAsyncLifetime
{
    public CliWorkspaceReport Report { get; private set; } = new();

    public string SecondPrinted { get; private set; } = string.Empty;

    public static CliWorkspaceSettings Offline() => new() { Environment = _ => null };

    public async ValueTask InitializeAsync()
    {
        var token = TestContext.Current.CancellationToken;
        Report = await CliWorkspaceApp.RunAsync([], new StringWriter(), Offline(), token);
        var second = await CliWorkspaceApp.RunAsync([], new StringWriter(), Offline(), token);
        SecondPrinted = second.Printed;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public sealed class CliWorkspaceTests(CliWorkspaceFixture fixture) : IClassFixture<CliWorkspaceFixture>
{
    private CliWorkspaceReport Report => fixture.Report;

    [Fact(Timeout = 120000)]
    public void The_host_starts_probes_the_fake_cli_and_logs_the_profile_version_line()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();

        Assert.Equal(0, Report.ExitCode);
        Assert.Equal("CLI profile fake-claude (claude-code) version 1.2.3", Report.VersionLine);
        Assert.Contains("Mode: offline", Report.Printed);
    }

    [Fact(Timeout = 120000)]
    public void A_read_only_task_completes_with_the_file_listing_in_the_answer_and_asks_for_no_approval()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var run = Report.Runs["reader"];

        Assert.Equal(AgentRunState.Completed, run.State);
        Assert.Contains("list .: README.md, src/", run.Answer);
        Assert.Contains("list src: greeting.txt", run.Answer);
        Assert.Contains("read README.md: # Greeter", run.Answer);
        // The bridge offers the typed workspace tools, including the allowlisted command.
        Assert.Contains(run.Answer, line => line.StartsWith("tools: ", StringComparison.Ordinal) && line.Contains("workspace_run_command", StringComparison.Ordinal));
        Assert.DoesNotContain(Report.Approvals, approval => approval.Label == "reader");
        Assert.DoesNotContain(run.Events, e => e.Type == AgentRunEventType.ApprovalRequested);
    }

    [Fact(Timeout = 120000)]
    public void A_write_pauses_the_run_once_with_a_summary_and_no_content_and_an_approval_resumes_the_same_run()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var run = Report.Runs["writer-approved"];

        var request = Assert.Single(run.Events, e => e.Type == AgentRunEventType.ApprovalRequested);
        var data = System.Text.Json.JsonSerializer.Serialize(request.Data);
        Assert.Contains("write notes.txt (23 bytes)", data);
        Assert.DoesNotContain("Reviewed by the sample", data);
        Assert.DoesNotContain("arguments", data, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(AgentRunState.Completed, run.State);
        Assert.All(run.Events, e => Assert.Equal(run.RunId, e.RunId.Value));
        Assert.Contains("write notes.txt: Wrote 23 bytes to notes.txt.", run.Answer);
        // The workspace is private to an attempt and removed after it, so the file is proved inside the attempt that wrote it.
        Assert.Contains("readback notes.txt: Reviewed by the sample.", run.Answer);
        Assert.Equal(CliApprovalState.Consumed, Assert.Single(Report.Approvals, a => a.Label == "writer-approved").Record.State);
        Assert.Equal(2, Report.Ledger.Count(row => row.Label == "writer-approved"));
    }

    [Fact(Timeout = 120000)]
    public void A_rejection_leaves_the_file_absent_and_the_next_attempt_is_told()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var run = Report.Runs["writer-rejected"];

        Assert.Equal(AgentRunState.Completed, run.State);
        Assert.Contains("write notes.txt: skipped, the request was rejected", run.Answer);
        Assert.Contains("readback notes.txt: error: The file does not exist.", run.Answer);
        Assert.Equal(CliApprovalState.Rejected, Assert.Single(Report.Approvals, a => a.Label == "writer-rejected").Record.State);
    }

    [Fact(Timeout = 120000)]
    public void An_approval_past_its_lifetime_fails_the_run_with_the_expiry_reason_and_a_cancelled_waiting_run_revokes_its_approval()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();

        Assert.Equal(AgentRunState.Failed, Report.Runs["writer-expired"].State);
        Assert.Contains("Decision refused: The approval expired before it was decided, so the run was ended.", Report.Printed);
        Assert.Contains("Failure reason: approval_expired", Report.Printed);
        Assert.Equal(AgentRunState.Cancelled, Report.Runs["writer-cancelled"].State);
        Assert.Equal(CliApprovalState.Revoked, Assert.Single(Report.Approvals, a => a.Label == "writer-cancelled").Record.State);
        Assert.Contains("A later decision is refused.", Report.Printed);
    }

    [Fact(Timeout = 120000)]
    public void A_parent_path_and_a_reserved_name_are_refused_before_any_approval_is_requested()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var run = Report.Runs["refused"];

        Assert.Equal(AgentRunState.Completed, run.State);
        Assert.Contains("write ../escape.txt: The path must stay inside the workspace.", run.Answer);
        Assert.Contains("write AGENTS.md: That path is reserved for the CLI's configuration.", run.Answer);
        Assert.DoesNotContain(Report.Approvals, approval => approval.Label == "refused");
        Assert.DoesNotContain(run.Events, e => e.Type == AgentRunEventType.ApprovalRequested);
    }

    [Fact(Timeout = 120000)]
    public void The_gateway_cap_stops_the_process_ends_the_run_budget_exceeded_and_ledgers_the_metered_tokens_once()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var run = Report.Runs["capped"];

        Assert.Equal(AgentRunEventType.BudgetExceeded, run.Events.Last().Type);
        Assert.DoesNotContain(run.Events, e => e.Type == AgentRunEventType.RunCompleted);
        var record = Assert.Single(Report.Ledger, row => row.Label == "capped").Record;
        // Two admitted calls of 300 input and 100 output tokens; the third is refused. The tokens the fake CLI reports itself are ignored.
        Assert.Equal(2 * (ScriptedUpstream.InputTokensPerCall + ScriptedUpstream.OutputTokensPerCall), record.Tokens);
        Assert.Equal("anthropic", record.ModuleName); // the provider of the route the attempt ran on
        Assert.Equal("claude-code", record.Executor);
        Assert.Null(record.Cost);
        // 1 (reader) + 2 (writer approved) + 2 (writer rejected) + 1 (expired) + 1 (cancelled) + 2 (capped)
        Assert.Equal(9, Report.UpstreamRequests);
        Assert.True(Report.UpstreamSawOnlyTheRealKey);
    }

    [Fact(Timeout = 120000)]
    public void A_profile_without_containment_is_refused_before_the_process_starts_under_RequireContainment_with_a_limited_budget()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var run = Report.Runs["open"];

        Assert.Equal(AgentRunEventType.BudgetExceeded, run.Events.Last().Type);
        Assert.DoesNotContain(Report.Ledger, row => row.Label == "open");
        // Plans are created for the attempts that started: the 9 of the earlier scenarios, none for the refused run.
        Assert.Equal(9, Report.PlansCreated);
    }

    [Fact(Timeout = 120000)]
    public void No_key_value_is_printed_and_no_attempt_workspace_is_left_behind()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();

        Assert.False(string.IsNullOrEmpty(Report.ProviderKey));
        Assert.DoesNotContain(Report.ProviderKey!, Report.Printed, StringComparison.Ordinal);
        Assert.Equal(0, Report.AttemptFoldersLeft);
        Assert.Contains("Provider key printed anywhere: no", Report.Printed);
    }

    [Fact(Timeout = 120000)]
    public void The_printed_text_is_the_same_on_two_runs()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();

        Assert.Equal(Report.Printed, fixture.SecondPrinted);
    }

    [Fact(Timeout = 120000)]
    public async Task Real_mode_refuses_to_start_without_its_variables_or_the_cost_confirmation_and_offline_ignores_them()
    {
        var token = TestContext.Current.CancellationToken;
        var realWithout = new CliWorkspaceSettings { Environment = name => name == "LARI_SAMPLE_MODE" ? "real" : null };
        var missing = await CliWorkspaceApp.RunAsync([], new StringWriter(), realWithout, token);
        Assert.Equal(2, missing.ExitCode);
        Assert.Contains("Real mode needs LARI_SAMPLE_CLI_KIND, LARI_SAMPLE_CLI_PATH, LARI_SAMPLE_CLI_API_KEY, LARI_SAMPLE_CLI_MODEL", missing.Printed);

        var fakeExecutable = Path.Combine(AppContext.BaseDirectory, "fake-cli", OperatingSystem.IsWindows() ? "lari-fake-cli.exe" : "lari-fake-cli");
        var unconfirmed = new CliWorkspaceSettings
        {
            Environment = name => name switch
            {
                "LARI_SAMPLE_MODE" => "real",
                "LARI_SAMPLE_CLI_KIND" => "claude-code",
                "LARI_SAMPLE_CLI_PATH" => fakeExecutable,
                "LARI_SAMPLE_CLI_API_KEY" => "not-a-real-key",
                "LARI_SAMPLE_CLI_MODEL" => "model-id",
                _ => null,
            },
        };
        var refused = await CliWorkspaceApp.RunAsync([], new StringWriter(), unconfirmed, token);
        Assert.Equal(2, refused.ExitCode);
        Assert.Contains("Set LARI_SAMPLE_CONFIRM_COST=1 to confirm the cost and run.", refused.Printed);
        Assert.Empty(refused.Runs);
        Assert.DoesNotContain("not-a-real-key", refused.Printed, StringComparison.Ordinal);

        // Offline never reads the real-mode variables: the main run above used the fake CLI and the scripted upstream.
        Assert.Contains("Mode: offline", Report.Printed);
        Assert.NotNull(Report.ProviderKey);
    }

    [Fact(Timeout = 120000)]
    public void The_fake_cli_is_an_absolute_native_executable_and_not_a_cmd_or_bat_shim()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var path = Path.Combine(AppContext.BaseDirectory, "fake-cli", OperatingSystem.IsWindows() ? "lari-fake-cli.exe" : "lari-fake-cli");

        Assert.True(Path.IsPathFullyQualified(path));
        Assert.True(File.Exists(path));
        Assert.DoesNotContain(".cmd", path, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(".bat", path, StringComparison.OrdinalIgnoreCase);
    }
}

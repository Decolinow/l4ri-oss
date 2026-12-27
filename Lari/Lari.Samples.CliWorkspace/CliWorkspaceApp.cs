using System.Text;
using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Agents.Execution.Cli;
using Lari.Samples.Common;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lari.Samples.CliWorkspace;

/// <summary>Inputs a test substitutes: the environment lookup and the fake CLI location.</summary>
public sealed class CliWorkspaceSettings
{
    /// <summary>Reads an environment variable. Default: the process environment.</summary>
    public Func<string, string?> Environment { get; init; } = System.Environment.GetEnvironmentVariable;

    /// <summary>Absolute path of the fake CLI. Default: <c>fake-cli/</c> next to this assembly.</summary>
    public string? FakeCliPath { get; init; }
}

/// <summary>How a run ended, as the example reports it.</summary>
/// <param name="Label">The scenario label.</param>
/// <param name="RunId">The run id.</param>
/// <param name="State">The final state of the run.</param>
/// <param name="Events">Every event of every attempt, in order.</param>
/// <param name="Answer">The text of the answer of the last attempt, one entry per line.</param>
public sealed record CliRunOutcome(string Label, Guid RunId, AgentRunState State, IReadOnlyList<AgentRunEvent> Events, IReadOnlyList<string> Answer);

/// <summary>What a run of the example produced, beyond the text it printed. Tests assert on it.</summary>
public sealed class CliWorkspaceReport
{
    /// <summary>0 on success, 2 when real mode lacks a variable or confirmation, 3 when the fake CLI cannot be found.</summary>
    public int ExitCode { get; internal set; }

    /// <summary>The start-up log line that names the profile and the CLI version.</summary>
    public string? VersionLine { get; internal set; }

    /// <summary>Every run, by label.</summary>
    public IReadOnlyDictionary<string, CliRunOutcome> Runs { get; internal set; } = new Dictionary<string, CliRunOutcome>();

    /// <summary>The ledger records, in the order they were written, with the label of their run.</summary>
    public IReadOnlyList<(string Label, EmbeddingUsageRecord Record)> Ledger { get; internal set; } = [];

    /// <summary>The approval records at the end, with the label of their run.</summary>
    public IReadOnlyList<(string Label, CliApprovalRecord Record)> Approvals { get; internal set; } = [];

    /// <summary>The provider key of the scripted upstream (offline only). Tests assert it is never printed.</summary>
    public string? ProviderKey { get; internal set; }

    /// <summary>Model calls that reached the scripted upstream.</summary>
    public int UpstreamRequests { get; internal set; }

    /// <summary>True when every upstream request carried the real key, which only the metering gateway holds.</summary>
    public bool UpstreamSawOnlyTheRealKey { get; internal set; }

    /// <summary>Attempts the plan factory created (a refused run creates none).</summary>
    public int PlansCreated { get; internal set; }

    /// <summary>Attempt folders still under the workspace root at the end of the run.</summary>
    public int AttemptFoldersLeft { get; internal set; }

    /// <summary>Everything the example printed.</summary>
    public string Printed { get; internal set; } = string.Empty;
}

/// <summary>The CLI agent workspace example.</summary>
public static class CliWorkspaceApp
{
    /// <summary>Real mode: <c>claude-code</c>, <c>codex</c> or <c>opencode</c>. No default.</summary>
    public const string KindVariable = "LARI_SAMPLE_CLI_KIND";

    /// <summary>Real mode: the absolute path of the installed CLI. No default.</summary>
    public const string PathVariable = "LARI_SAMPLE_CLI_PATH";

    /// <summary>Real mode: the provider key. No default; enter it with the secure prompt, never on a command line.</summary>
    public const string KeyVariable = "LARI_SAMPLE_CLI_API_KEY";

    /// <summary>Real mode: the model id.</summary>
    public const string ModelVariable = "LARI_SAMPLE_CLI_MODEL";

    /// <summary>Real mode: the provider (default by kind). Optional.</summary>
    public const string ProviderVariable = "LARI_SAMPLE_CLI_PROVIDER";

    /// <summary>Real mode: the per-attempt token cap of the metering gateway (default 20000). Optional.</summary>
    public const string MaxTokensVariable = "LARI_SAMPLE_CLI_MAX_TOKENS";

    private const string Tenant = SampleHostDefaults.TenantId;
    private const string LimitedTenant = "tenant-limited";
    private const string User = "sample-user";
    private const string Reviewer = "sample-reviewer";
    private const string ProfileId = "fake-claude";
    private const string OpenProfileId = "fake-claude-open";
    private const string ConnectionId = "upstream";
    private const string Model = "sample-model";
    private const string WrittenContent = "Reviewed by the sample.";

    /// <summary>Runs the example. <paramref name="args"/> may contain <c>--json</c>.</summary>
    public static async Task<CliWorkspaceReport> RunAsync(
        string[] args,
        TextWriter output,
        CliWorkspaceSettings? settings = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        settings ??= new CliWorkspaceSettings();
        var report = new CliWorkspaceReport();
        var printed = new StringWriter();
        var tee = new TeeWriter(output, printed);
        var console = new SampleConsole(args, tee);
        var mode = SampleMode.FromEnvironment(settings.Environment);
        console.Banner("CLI agent workspace", mode);

        // Resolve the executable and the connection first, so a missing input is refused before anything starts.
        var plan = mode.IsReal ? RealPlan(settings, console, mode, tee) : OfflinePlan(settings, console);
        if (plan is null)
        {
            report.ExitCode = mode.IsReal ? 2 : 3;
            report.Printed = printed.ToString();
            return report;
        }

        var root = Path.Combine(Path.GetTempPath(), "lari-samples", "cli-workspace-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        if (!mode.IsReal)
        {
            plan = UseLauncher(plan, root);
        }

        ScriptedUpstream? upstream = null;
        IHost? host = null;
        try
        {
            if (!mode.IsReal)
            {
                upstream = await ScriptedUpstream.StartAsync().ConfigureAwait(false);
                report.ProviderKey = upstream.RealKey;
            }

            var clock = new ManualTimeProvider();
            var log = new CapturingLoggerProvider();
            host = BuildHost(plan, upstream, root, clock, log);

            console.Step("Start the host and probe the CLI");
            await host.StartAsync(cancellationToken).ConfigureAwait(false);
            report.VersionLine = log.Messages.FirstOrDefault(message => message.StartsWith("CLI profile ", StringComparison.Ordinal));
            console.Line(report.VersionLine ?? "CLI profile line not found.");
            console.Line("The provider key and the upstream address stay in the host: the CLI gets a loopback address and a per-attempt token.");

            var services = host.Services;
            await services.EnableSampleModulesAsync(Tenant).ConfigureAwait(false);
            await services.EnableSampleModulesAsync(LimitedTenant).ConfigureAwait(false);
            // The workspace tools need the tool permission, and writing also the file write one; the sample has no sign-in, so it
            // stores the profile directly.
            await SampleAccess.SeedUserAsync(
                services, User, "sample-user@example.com", "Sample User",
                permissions: [LariPermissions.ToolsExecute, LariPermissions.ToolsFilesWrite],
                cancellationToken: cancellationToken).ConfigureAwait(false);
            var driver = new Driver(services, clock, console, mode.IsReal);
            await driver.RegisterAgentsAsync(plan, cancellationToken).ConfigureAwait(false);

            await driver.ReadOnlyAsync(cancellationToken).ConfigureAwait(false);
            await driver.ApprovalAsync(cancellationToken).ConfigureAwait(false);
            if (!mode.IsReal)
            {
                await driver.RefusalsAsync(cancellationToken).ConfigureAwait(false);
                await driver.GatewayCapAsync(upstream!, cancellationToken).ConfigureAwait(false);
                await driver.ContainmentAsync(upstream!, cancellationToken).ConfigureAwait(false);
            }

            await driver.LedgerAsync(cancellationToken).ConfigureAwait(false);
            report.Runs = driver.Runs;
            report.Ledger = await driver.LedgerRowsAsync(cancellationToken).ConfigureAwait(false);
            report.Approvals = await driver.ApprovalRowsAsync(cancellationToken).ConfigureAwait(false);
            report.PlansCreated = services.GetRequiredService<WorkspacePlanFactory>().PlansCreated;
            report.UpstreamRequests = upstream?.RequestCount ?? 0;
            report.UpstreamSawOnlyTheRealKey = upstream?.EveryRequestUsedTheRealKey ?? true;
            report.AttemptFoldersLeft = Directory.GetDirectories(plan.WorkspaceRoot(root)).Length;

            console.Step("Check what is left");
            console.Line($"Attempt workspace folders left under the root: {report.AttemptFoldersLeft}");
            console.Line(upstream is null
                ? "Provider key printed anywhere: not checked in real mode (the key is never read by this example's output code)."
                : "Provider key printed anywhere: " + (printed.ToString().Contains(upstream.RealKey, StringComparison.Ordinal) ? "yes" : "no"));
            console.WriteResults();
            return report;
        }
        finally
        {
            if (host is not null)
            {
                await host.StopAsync(CancellationToken.None).ConfigureAwait(false);
                host.Dispose();
            }

            if (upstream is not null)
            {
                await upstream.DisposeAsync().ConfigureAwait(false);
            }

            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
                // A leftover temp folder is harmless; the folder holds only synthetic files.
            }

            report.Printed = printed.ToString();
        }
    }

    private sealed record Plan(
        string Kind, string Executable, string Provider, string Model, string? ApiKey, string? BaseUrl, string FakeExecutable, int MaxTokens, bool Real)
    {
        public string WorkspaceRoot(string root) => Path.Combine(root, "attempts");
    }

    private static Plan? OfflinePlan(CliWorkspaceSettings settings, SampleConsole console)
    {
        var path = settings.FakeCliPath ?? Path.Combine(
            AppContext.BaseDirectory, "fake-cli", OperatingSystem.IsWindows() ? "lari-fake-cli.exe" : "lari-fake-cli");
        if (!File.Exists(path))
        {
            console.Line("The fake CLI was not found next to this program. Build the solution (the FakeCli project) first.");
            return null;
        }

        return new Plan(AgentExecutionKinds.ClaudeCode, path, "anthropic", Model, null, null, path, 1000, Real: false);
    }

    /// <summary>
    /// On Linux and macOS the fake CLI is an application host that finds its runtime through <c>DOTNET_ROOT</c>, a registered
    /// install location or the distribution's default folder. The library starts it (the start-up probe and the allowlisted
    /// command) with a minimal environment that has no <c>DOTNET_ROOT</c>, so a .NET SDK installed under a user folder would
    /// not be found. A one-line launcher in the run's temporary folder hands the application host the root of the runtime this
    /// process runs on, so the example needs no machine registration. Windows application hosts find the runtime by themselves
    /// and start directly.
    /// </summary>
    private static Plan UseLauncher(Plan plan, string root)
    {
        if (OperatingSystem.IsWindows())
        {
            return plan;
        }

        var launcher = Path.Combine(root, "lari-fake-cli-launcher");
        File.WriteAllText(
            launcher,
            $"#!/bin/sh\nDOTNET_ROOT={ShellQuote(WorkspacePlanFactory.DotnetRoot())} exec {ShellQuote(plan.Executable)} \"$@\"\n");
        File.SetUnixFileMode(launcher, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return plan with { Executable = launcher, FakeExecutable = launcher };
    }

    private static string ShellQuote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private static Plan? RealPlan(CliWorkspaceSettings settings, SampleConsole console, SampleMode mode, TextWriter output)
    {
        string? Read(string name) => settings.Environment(name) is { Length: > 0 } value ? value : null;
        var missing = new[] { KindVariable, PathVariable, KeyVariable, ModelVariable }.Where(name => Read(name) is null).ToList();
        if (missing.Count > 0)
        {
            console.Line("Real mode needs " + string.Join(", ", missing) + " (no defaults; the key is entered with the secure prompt, never on a command line).");
            return null;
        }

        var kind = Read(KindVariable)!;
        if (kind is not (AgentExecutionKinds.ClaudeCode or AgentExecutionKinds.Codex or AgentExecutionKinds.OpenCode))
        {
            console.Line($"{KindVariable} must be claude-code, codex or opencode.");
            return null;
        }

        var executable = Read(PathVariable)!;
        if (!Path.IsPathFullyQualified(executable))
        {
            console.Line($"{PathVariable} must be an absolute path to the installed CLI (a .cmd or .bat shim is refused by the library).");
            return null;
        }

        // The run changes a workspace and spends tokens: print the warning and require the confirmation first.
        console.Line("Real mode runs the installed CLI, spends provider tokens and sends the task text of this example to the provider.");
        console.Line("The run is capped by the metering gateway; the CLI can still change its private workspace (writes need an approval).");
        if (!mode.TryConfirmCost(output))
        {
            return null;
        }

        var provider = Read(ProviderVariable) ?? kind switch
        {
            AgentExecutionKinds.Codex => "openai",
            _ => "anthropic",
        };
        var maxTokens = int.TryParse(Read(MaxTokensVariable), out var parsed) && parsed > 0 ? parsed : 20_000;
        return new Plan(kind, executable, provider, Read(ModelVariable)!, Read(KeyVariable), Read("LARI_SAMPLE_CLI_BASE_URL"), executable, maxTokens, Real: true);
    }

    private static IHost BuildHost(Plan plan, ScriptedUpstream? upstream, string root, ManualTimeProvider clock, CapturingLoggerProvider log)
    {
        var workspaceRoot = plan.WorkspaceRoot(root);
        Directory.CreateDirectory(workspaceRoot);
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Runtime:CliAgents:Enabled"] = "true",
            ["Runtime:CliAgents:WorkspaceRoot"] = workspaceRoot,
            ["Runtime:CliAgents:TimeoutSeconds"] = plan.Real ? "600" : "60",
            ["Runtime:CliAgents:BudgetPolicy"] = "RequireContainment",
        };
        void Profile(int index, string id, string tenant, string containment)
        {
            var prefix = $"Runtime:CliAgents:Profiles:{index}:";
            values[prefix + "Id"] = id;
            values[prefix + "TenantId"] = tenant;
            values[prefix + "ExecutionKind"] = plan.Kind;
            values[prefix + "Revision"] = "1";
            values[prefix + "Executable"] = plan.Executable;
            values[prefix + "BudgetContainment"] = containment;
            values[prefix + "MaxTokensPerAttempt"] = plan.MaxTokens.ToString(System.Globalization.CultureInfo.InvariantCulture);
            values[prefix + "Workspace:Enabled"] = "true";
            // The one allowlisted command is the fake CLI's own echo with a fixed argument: it cannot write a file.
            if (!plan.Real)
            {
                values[prefix + "Workspace:Commands:0:Name"] = "echo-tool";
                values[prefix + "Workspace:Commands:0:Executable"] = plan.FakeExecutable;
                values[prefix + "Workspace:Commands:0:Arguments:0"] = "--echo-tool";
                values[prefix + "Workspace:Commands:0:Arguments:1"] = "fixed-argument";
            }

            values[prefix + "Connections:0:Id"] = ConnectionId;
            values[prefix + "Connections:0:Provider"] = plan.Provider;
            values[prefix + "Connections:0:Models:0"] = plan.Model;
            values[prefix + "Connections:0:ApiKey"] = upstream?.RealKey ?? plan.ApiKey;
            if ((upstream?.BaseAddress ?? plan.BaseUrl) is { } baseUrl)
            {
                values[prefix + "Connections:0:BaseUrl"] = baseUrl;
            }
        }

        Profile(0, ProfileId, Tenant, "Gateway");
        // The second profile has no containment: with a limited budget and RequireContainment it is refused before it starts.
        Profile(1, OpenProfileId, LimitedTenant, "None");
        builder.Configuration.AddInMemoryCollection(values);

        builder.Services.AddLogging(logging => logging.AddProvider(log));
        var approvals = new InMemoryCliApprovalStore(clock);
        builder.Services.AddSingleton<ICliApprovalStore>(approvals);
        var seed = Path.Combine(AppContext.BaseDirectory, "data", "seed");
        builder.Services.AddSingleton(provider => new WorkspacePlanFactory(
            new DefaultCliExecutionPlanFactory(
                provider.GetRequiredService<CliAgentOptions>(),
                provider.GetRequiredService<ICliApprovalStore>(),
                provider.GetRequiredService<ICliSessionStore>(),
                files: null,
                logger: provider.GetService<ILogger<DefaultCliExecutionPlanFactory>>()),
            seed));
        builder.Services.AddSingleton<ICliExecutionPlanFactory>(provider => provider.GetRequiredService<WorkspacePlanFactory>());
        builder.Services.AddLariCliAgentExecution(builder.Configuration);
        builder.Services.AddLariSampleHost(new SampleOptions { WorkspaceDirectory = Path.Combine(root, "agent-workspace") });
        return builder.Build();
    }

    /// <summary>Registers the agents and drives the scenarios.</summary>
    private sealed class Driver(IServiceProvider services, ManualTimeProvider clock, SampleConsole console, bool real)
    {
        private readonly Dictionary<string, CliRunOutcome> _runs = new(StringComparer.Ordinal);
        private readonly Dictionary<string, AgentDefinition> _agents = new(StringComparer.Ordinal);
        private readonly Dictionary<Guid, string> _labels = [];

        public IReadOnlyDictionary<string, CliRunOutcome> Runs => _runs;

        private IAgentRuntime Runtime => services.GetRequiredService<IAgentRuntime>();

        private ICliApprovalStore Approvals => services.GetRequiredService<ICliApprovalStore>();

        private static string Script(params string[] lines) =>
            "You are a coding assistant working in a private workspace.\nFAKE-CLI-SCRIPT\n" + string.Join('\n', lines) + "\nEND-FAKE-CLI-SCRIPT\n";

        public async Task RegisterAgentsAsync(Plan plan, CancellationToken cancellationToken)
        {
            var registry = services.GetRequiredService<IMutableAgentRegistry>();
            async Task Add(string name, string tenant, string profile, string prompt)
            {
                var agent = AgentDefinitions.CreateDefault(name, $"{name} of the CLI workspace example.", prompt, tenantId: tenant) with
                {
                    ExecutionKind = plan.Kind,
                    ExecutionProfileId = profile,
                    ProviderConnectionId = ConnectionId,
                    ModelId = plan.Model,
                };
                await registry.RegisterAsync(agent, cancellationToken).ConfigureAwait(false);
                _agents[name] = agent;
            }

            if (real)
            {
                await Add("reader", Tenant, ProfileId, "You work in a private workspace through the workspace tools. List the files, read README.md and summarise it.").ConfigureAwait(false);
                await Add("writer", Tenant, ProfileId, $"You work in a private workspace through the workspace tools. Write a file notes.txt whose content is exactly: {WrittenContent}").ConfigureAwait(false);
                return;
            }

            await Add("reader", Tenant, ProfileId, Script("tools", "list .", "list src", "read README.md", "model 1 200", "answer")).ConfigureAwait(false);
            // The model call comes first, so the paused attempt has a deterministic usage; the write needs an approval.
            await Add("writer", Tenant, ProfileId, Script("list .", "model 1 200", $"write notes.txt|{WrittenContent}", "readback notes.txt", "answer")).ConfigureAwait(false);
            await Add("refused", Tenant, ProfileId, Script("write ../escape.txt|x", "write AGENTS.md|x", "answer")).ConfigureAwait(false);
            await Add("capped", Tenant, ProfileId, Script("model 3 300", "answer")).ConfigureAwait(false);
            await Add("open", LimitedTenant, OpenProfileId, Script("model 1 200", "answer")).ConfigureAwait(false);
        }

        // --- scenarios ---------------------------------------------------------------------------------------------

        public async Task ReadOnlyAsync(CancellationToken cancellationToken)
        {
            console.Step("Read-only task: no approval");
            var run = await StartAsync("reader", "reader", Tenant, "List the workspace and read the README.", cancellationToken).ConfigureAwait(false);
            Finish(run, "reader");
            Describe(_runs["reader"]);
            var pending = (await Approvals.ListAsync(Tenant, User, cancellationToken).ConfigureAwait(false)).Count;
            console.Line($"Approvals requested: {pending}");
        }

        public async Task ApprovalAsync(CancellationToken cancellationToken)
        {
            console.Step("Write that needs approval: pause, approve, resume on the same run");
            var run = await StartAsync("writer", "writer-approved", Tenant, "Write the notes file.", cancellationToken).ConfigureAwait(false);
            var first = PrintApprovalRequest(run);
            console.Line($"State after the first attempt: {await StateAsync(run, cancellationToken).ConfigureAwait(false)}");
            var record = (await Approvals.ListAsync(Tenant, User, cancellationToken).ConfigureAwait(false)).First(r => r.RunId == run.RunId);
            console.Line($"Pending approval: {record.Summary} ({record.State.ToString().ToLowerInvariant()})");
            await Runtime.ApproveToolAsync(new AgentRunId(run.RunId), Tenant, first, Reviewer, cancellationToken).ConfigureAwait(false);
            console.Line($"Decision by {Reviewer}: approved");
            var resumed = await ResumeAsync(run, cancellationToken).ConfigureAwait(false);
            Finish(resumed, "writer-approved");
            console.Line($"Resumed on the same run id: {resumed.Events.All(e => e.RunId.Value == run.RunId)}");
            Describe(_runs["writer-approved"]);
            console.Line($"Approval state after the resume: {StateName(await FindAsync(run.RunId, cancellationToken).ConfigureAwait(false))}");

            console.Line();
            console.Line("Rejection:");
            var rejected = await StartAsync("writer", "writer-rejected", Tenant, "Write the notes file.", cancellationToken).ConfigureAwait(false);
            var rejectedCall = PrintApprovalRequest(rejected);
            await Runtime.RejectToolAsync(new AgentRunId(rejected.RunId), Tenant, rejectedCall, decidedBy: Reviewer, cancellationToken: cancellationToken).ConfigureAwait(false);
            var afterRejection = await ResumeAsync(rejected, cancellationToken).ConfigureAwait(false);
            Finish(afterRejection, "writer-rejected");
            Describe(_runs["writer-rejected"]);
            console.Line($"Approval state: {StateName(await FindAsync(rejected.RunId, cancellationToken).ConfigureAwait(false))}");

            console.Line();
            console.Line("Expiry:");
            var expiring = await StartAsync("writer", "writer-expired", Tenant, "Write the notes file.", cancellationToken).ConfigureAwait(false);
            var expiringCall = PrintApprovalRequest(expiring);
            clock.Advance(TimeSpan.FromHours(2));
            console.Line("Two hours pass (ApprovalMinutes is 60).");
            try
            {
                await Runtime.ApproveToolAsync(new AgentRunId(expiring.RunId), Tenant, expiringCall, Reviewer, cancellationToken).ConfigureAwait(false);
                console.Line("The decision was accepted (unexpected).");
            }
            catch (InvalidOperationException ex)
            {
                console.Line($"Decision refused: {ex.Message}");
            }

            var expiredState = await StateAsync(expiring, cancellationToken).ConfigureAwait(false);
            console.Line($"Run state: {expiredState}");
            var expiredRun = await RunStore.GetAsync(new AgentRunId(expiring.RunId), Tenant, cancellationToken).ConfigureAwait(false);
            _runs["writer-expired"] = new CliRunOutcome("writer-expired", expiring.RunId, expiredRun?.State ?? AgentRunState.Failed, expiring.Events, []);
            var reason = ReasonOf(await RunEventsAsync(expiring.RunId, cancellationToken).ConfigureAwait(false));
            console.Line($"Failure reason: {reason ?? "none"}");

            console.Line();
            console.Line("Cancelling a waiting run:");
            var cancelled = await StartAsync("writer", "writer-cancelled", Tenant, "Write the notes file.", cancellationToken).ConfigureAwait(false);
            var cancelledCall = PrintApprovalRequest(cancelled);
            await Runtime.CancelWaitingRunAsync(new AgentRunId(cancelled.RunId), Tenant, cancellationToken).ConfigureAwait(false);
            var cancelledRun = await RunStore.GetAsync(new AgentRunId(cancelled.RunId), Tenant, cancellationToken).ConfigureAwait(false);
            _runs["writer-cancelled"] = new CliRunOutcome("writer-cancelled", cancelled.RunId, cancelledRun?.State ?? AgentRunState.Cancelled, cancelled.Events, []);
            console.Line($"Run state: {cancelledRun?.State}");
            console.Line($"Approval state: {StateName(await FindAsync(cancelled.RunId, cancellationToken).ConfigureAwait(false))}");
            try
            {
                await Runtime.ApproveToolAsync(new AgentRunId(cancelled.RunId), Tenant, cancelledCall, Reviewer, cancellationToken).ConfigureAwait(false);
                console.Line("A later decision was accepted (unexpected).");
            }
            catch (InvalidOperationException)
            {
                console.Line("A later decision is refused.");
            }
        }

        public async Task RefusalsAsync(CancellationToken cancellationToken)
        {
            console.Step("Paths refused before any approval is requested");
            var run = await StartAsync("refused", "refused", Tenant, "Try to write outside the workspace.", cancellationToken).ConfigureAwait(false);
            Finish(run, "refused");
            Describe(_runs["refused"]);
            var requested = (await Approvals.ListAsync(Tenant, User, cancellationToken).ConfigureAwait(false)).Count(r => r.RunId == run.RunId);
            console.Line($"Approvals requested by this run: {requested}");
        }

        public async Task GatewayCapAsync(ScriptedUpstream upstream, CancellationToken cancellationToken)
        {
            console.Step("Metering gateway: the cap stops the third model call");
            var before = upstream.RequestCount;
            var run = await StartAsync("capped", "capped", Tenant, "Make three model calls.", cancellationToken).ConfigureAwait(false);
            Finish(run, "capped");
            var last = run.Events.Last().Type;
            console.Line($"Last event: {last}");
            console.Line($"Model calls that reached the upstream: {upstream.RequestCount - before} (the third was answered 429 by the gateway and the process was stopped)");
            console.Line($"Every upstream call carried the real key, held only by the gateway: {upstream.EveryRequestUsedTheRealKey}");
            var ledger = (await Usage.ListAsync(Tenant, cancellationToken: cancellationToken).ConfigureAwait(false)).Where(r => r.RunId == run.RunId.ToString()).ToList();
            console.Line($"Ledger records for this run: {ledger.Count}, tokens {ledger.Sum(r => r.Tokens)} (the metered tokens, once)");
        }

        public async Task ContainmentAsync(ScriptedUpstream upstream, CancellationToken cancellationToken)
        {
            console.Step("RequireContainment: a limited budget refuses a profile without containment");
            var budgets = services.GetRequiredService<IBudgetStore>();
            await budgets.UpsertAsync(
                new LariBudget(Guid.NewGuid(), LimitedTenant, LimitType: BudgetLimitType.Tokens, Limit: 1000), cancellationToken).ConfigureAwait(false);
            var plans = services.GetRequiredService<WorkspacePlanFactory>();
            var plansBefore = plans.PlansCreated;
            var requestsBefore = upstream.RequestCount;
            var run = await StartAsync("open", "open", LimitedTenant, "Make one model call.", cancellationToken).ConfigureAwait(false);
            Finish(run, "open");
            console.Line($"Last event: {run.Events.Last().Type}");
            console.Line($"Attempts planned: {plans.PlansCreated - plansBefore}; model calls: {upstream.RequestCount - requestsBefore} (refused before the process starts)");
        }

        public async Task LedgerAsync(CancellationToken cancellationToken)
        {
            console.Step("Ledger, one record per attempt");
            var rows = await LedgerRowsAsync(cancellationToken).ConfigureAwait(false);
            var attempt = new Dictionary<string, int>(StringComparer.Ordinal);
            var table = rows.Select(row =>
            {
                attempt[row.Label] = attempt.GetValueOrDefault(row.Label) + 1;
                return (IReadOnlyList<string>)
                [
                    row.Label,
                    attempt[row.Label].ToString(System.Globalization.CultureInfo.InvariantCulture),
                    row.Record.ModuleName ?? string.Empty,
                    row.Record.Model ?? string.Empty,
                    row.Record.Tokens.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    row.Record.Cost?.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture) ?? "unknown",
                ];
            }).ToList();
            console.Table("ledger", ["run", "attempt", "module", "model", "tokens", "cost"], table);
            console.Line("ModuleName is the execution kind. Cost is unknown unless a price is configured for the provider and model; it is never zero.");
        }

        // --- helpers -----------------------------------------------------------------------------------------------

        private IRunStore RunStore => services.GetRequiredService<IRunStore>();

        private IEmbeddingUsageStore Usage => services.GetRequiredService<IEmbeddingUsageStore>();

        private sealed record Started(Guid RunId, Guid SessionId, string Tenant, List<AgentRunEvent> Events);

        private async Task<Started> StartAsync(string agentName, string label, string tenant, string input, CancellationToken cancellationToken)
        {
            var sessionId = Guid.CreateVersion7();
            await services.GetRequiredService<IChatSessionStore>()
                .UpsertAsync(new ChatSession(sessionId, tenant, clock.GetUtcNow(), User), cancellationToken).ConfigureAwait(false);
            var runId = Guid.CreateVersion7();
            _labels[runId] = label;
            var started = new Started(runId, sessionId, tenant, []);
            await foreach (var evt in Runtime.RunAsync(
                new AgentRunRequest(_agents[agentName].Id, input)
                {
                    TenantId = tenant,
                    UserId = User,
                    SessionId = sessionId.ToString(),
                    RunId = runId,
                }, cancellationToken).ConfigureAwait(false))
            {
                started.Events.Add(evt);
            }

            return started;
        }

        private async Task<Started> ResumeAsync(Started run, CancellationToken cancellationToken)
        {
            var added = new List<AgentRunEvent>();
            await foreach (var evt in Runtime.ResumeAsync(new AgentRunId(run.RunId), run.Tenant, cancellationToken).ConfigureAwait(false))
            {
                added.Add(evt);
            }

            return new Started(run.RunId, run.SessionId, run.Tenant, [.. run.Events, .. added]);
        }

        private void Finish(Started run, string label)
        {
            var last = run.Events.LastOrDefault(e => e.Type is AgentRunEventType.RunCompleted or AgentRunEventType.RunFailed
                or AgentRunEventType.RunCancelled or AgentRunEventType.BudgetExceeded);
            var state = last?.Type switch
            {
                AgentRunEventType.RunCompleted => AgentRunState.Completed,
                AgentRunEventType.RunCancelled => AgentRunState.Cancelled,
                AgentRunEventType.RunFailed or AgentRunEventType.BudgetExceeded => AgentRunState.Failed,
                _ => AgentRunState.WaitingForApproval,
            };
            // The answer: the output deltas after the last attempt began.
            var start = run.Events.FindLastIndex(e => e.Type is AgentRunEventType.AgentStarted or AgentRunEventType.RunStarted);
            var text = new StringBuilder();
            foreach (var evt in run.Events.Skip(Math.Max(0, start)).Where(e => e.Type == AgentRunEventType.OutputDeltaProduced))
            {
                text.Append(evt.Message);
            }

            var answer = text.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            _runs[label] = new CliRunOutcome(label, run.RunId, state, run.Events, answer);
        }

        private void Describe(CliRunOutcome run)
        {
            console.Line($"Run {run.Label}: {run.State}");
            if (run.Answer.Count > 0)
            {
                console.Line("Answer:");
                foreach (var line in run.Answer)
                {
                    console.Line("  " + line);
                }
            }
        }

        /// <summary>Prints the one ApprovalRequested event of the run (a summary, never arguments) and returns its tool call id.</summary>
        private string PrintApprovalRequest(Started run)
        {
            var approval = run.Events.Single(e => e.Type == AgentRunEventType.ApprovalRequested);
            var data = JsonSerializer.SerializeToElement(approval.Data);
            var text = data.GetRawText();
            console.Line($"ApprovalRequested: {data.GetProperty("toolName").GetString()}: {data.GetProperty("summary").GetString()}");
            console.Line($"The event carries the arguments or the file content: {(text.Contains(WrittenContent, StringComparison.Ordinal) || text.Contains("arguments", StringComparison.OrdinalIgnoreCase) ? "yes" : "no")}");
            return data.GetProperty("toolCallId").GetString()!;
        }

        private async Task<AgentRunState> StateAsync(Started run, CancellationToken cancellationToken) =>
            (await RunStore.GetAsync(new AgentRunId(run.RunId), run.Tenant, cancellationToken).ConfigureAwait(false))?.State ?? AgentRunState.Failed;

        private async Task<IReadOnlyList<AgentRunEvent>> RunEventsAsync(Guid runId, CancellationToken cancellationToken)
        {
            var bus = services.GetRequiredService<IRunEventBus>();
            var events = new List<AgentRunEvent>();
            await foreach (var evt in bus.SubscribeAsync(new AgentRunId(runId), 0, cancellationToken).ConfigureAwait(false))
            {
                events.Add(evt);
                if (evt.Type is AgentRunEventType.RunCompleted or AgentRunEventType.RunFailed or AgentRunEventType.RunCancelled)
                {
                    break;
                }
            }

            return events;
        }

        private static string? ReasonOf(IReadOnlyList<AgentRunEvent> events)
        {
            var failed = events.LastOrDefault(e => e.Type == AgentRunEventType.RunFailed);
            return failed?.Data is null ? null : JsonSerializer.SerializeToElement(failed.Data).TryGetProperty("reason", out var reason) ? reason.GetString() : null;
        }

        private async Task<CliApprovalRecord?> FindAsync(Guid runId, CancellationToken cancellationToken) =>
            (await Approvals.ListAsync(Tenant, User, cancellationToken).ConfigureAwait(false)).FirstOrDefault(r => r.RunId == runId);

        private static string StateName(CliApprovalRecord? record) => record?.State.ToString() ?? "none";

        public async Task<IReadOnlyList<(string Label, EmbeddingUsageRecord Record)>> LedgerRowsAsync(CancellationToken cancellationToken)
        {
            var rows = new List<(string, EmbeddingUsageRecord)>();
            foreach (var tenant in new[] { Tenant, LimitedTenant })
            {
                foreach (var record in await Usage.ListAsync(tenant, cancellationToken: cancellationToken).ConfigureAwait(false))
                {
                    var label = Guid.TryParse(record.RunId, out var id) && _labels.TryGetValue(id, out var known) ? known : "other";
                    rows.Add((label, record));
                }
            }

            return rows.OrderBy(row => row.Item2.CreatedAt).ThenBy(row => row.Item1, StringComparer.Ordinal).ToList();
        }

        public async Task<IReadOnlyList<(string Label, CliApprovalRecord Record)>> ApprovalRowsAsync(CancellationToken cancellationToken)
        {
            var rows = new List<(string, CliApprovalRecord)>();
            foreach (var record in await Approvals.ListAsync(Tenant, null, cancellationToken).ConfigureAwait(false))
            {
                var label = record.RunId is { } id && _labels.TryGetValue(id, out var known) ? known : "other";
                rows.Add((label, record));
            }

            return rows;
        }
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly object _gate = new();
        private readonly List<string> _messages = [];

        public IReadOnlyList<string> Messages
        {
            get
            {
                lock (_gate)
                {
                    return _messages.ToArray();
                }
            }
        }

        public ILogger CreateLogger(string categoryName) => new Capture(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Capture(CapturingLoggerProvider owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                // Only the start-up check of the CLI profiles is kept: it is the line the example prints.
                if (category.EndsWith("CliStartupCheck", StringComparison.Ordinal))
                {
                    lock (owner._gate)
                    {
                        owner._messages.Add(formatter(state, exception));
                    }
                }
            }
        }
    }

    /// <summary>Writes to two writers, so the example can check that something never appeared in what it printed.</summary>
    private sealed class TeeWriter(TextWriter first, TextWriter second) : TextWriter
    {
        public override Encoding Encoding => first.Encoding;

        public override void Write(char value)
        {
            first.Write(value);
            second.Write(value);
        }

        public override void Write(string? value)
        {
            first.Write(value);
            second.Write(value);
        }

        public override void WriteLine(string? value)
        {
            first.WriteLine(value);
            second.WriteLine(value);
        }
    }
}

using System.Net.Http.Headers;
using System.Net.Http.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Execution;
using Lari.AI.Runtime.Agents.Execution.Cli;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Identity.Authorization;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Tests.Shared;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>
/// The workspace operations of a CLI attempt need the user's tool permission, however they are asked for; writing a file and
/// running a command also need the file write permission.
/// </summary>
public sealed class CliWorkspacePermissionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lari-wsperm-" + Guid.NewGuid().ToString("N"));
    private readonly InMemoryCliApprovalStore _approvals = new(new ManualClock());
    private static readonly string Exe = OperatingSystem.IsWindows() ? @"C:\Windows\System32\cmd.exe" : "/bin/sh";

    public CliWorkspacePermissionTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static CliWorkspaceOptions Workspace() => new()
    {
        Enabled = true,
        ApprovalRequired = ["run_command"],
        Commands = [new CliAllowedCommand { Name = "say", Executable = Exe }]
    };

    private static readonly (string Tool, string Arguments)[] Calls =
    [
        ("workspace_read_file", "{\"path\":\"a.txt\"}"),
        ("workspace_list_dir", "{}"),
        ("workspace_write_file", "{\"path\":\"b.txt\",\"content\":\"x\"}"),
        ("workspace_run_command", "{\"name\":\"say\"}")
    ];

    private async Task<(List<string> Listed, List<AgentToolCallOutcome> Outcomes)> UseAsync(IAgentToolGateway? inner)
    {
        var token = TestContext.Current.CancellationToken;
        File.WriteAllText(Path.Combine(_root, "a.txt"), "hello");
        var gateway = new CliWorkspaceToolGateway(inner, _root, Workspace(), _approvals, "t", "u", "s", "p\n1");
        var listed = (await gateway.ListAsync(token)).Select(t => t.Name).ToList();
        var outcomes = new List<AgentToolCallOutcome>();
        foreach (var (tool, arguments) in Calls) outcomes.Add(await gateway.CallAsync(tool, arguments, token));
        return (listed, outcomes);
    }

    private async Task AssertRefusedAsync((List<string> Listed, List<AgentToolCallOutcome> Outcomes) used)
    {
        Assert.DoesNotContain(used.Listed, name => name.StartsWith(CliWorkspaceToolGateway.Prefix, StringComparison.Ordinal));
        Assert.All(used.Outcomes, outcome =>
        {
            Assert.True(outcome.IsError);
            Assert.Contains("is not available for this run", outcome.Text);
        });
        Assert.False(File.Exists(Path.Combine(_root, "b.txt")));
        Assert.Empty(await _approvals.ListAsync("t", null, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AGatewayThatCannotTellWhoMayUseThemRefusesEveryWorkspaceOperation() =>
        await AssertRefusedAsync(await UseAsync(null));

    private sealed class Backend(Func<IAgentToolGateway, Task> script) : IAgentExecutionBackend
    {
        public string ExecutionKind => AgentExecutionKinds.Codex;

        public async IAsyncEnumerable<string> ExecuteAsync(AgentExecutionContext context,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await script(context.ToolGateway!);
            yield return "done";
        }
    }

    private async Task RunAsync(AccessFixture access, string userId, Func<IAgentToolGateway, Task> script)
    {
        var token = TestContext.Current.CancellationToken;
        var agent = AgentDefinitions.CreateDefault("cli", "d") with { ExecutionKind = AgentExecutionKinds.Codex };
        var runtime = new InMemoryAgentRuntime(agentRegistry: new InMemoryAgentRegistry([agent]),
            sessionStore: new InMemoryChatStore(), runStore: new InMemoryRunStore(),
            authorizationService: new DefaultAuthorizationService(access.Resolver), executionBackends: [new Backend(script)]);
        var events = await runtime.RunAsync(new AgentRunRequest(agent.Id, "go") { TenantId = "t", UserId = userId }, token)
            .ToListAsync(token);
        Assert.Contains(events, e => e.Type == AgentRunEventType.RunCompleted);
    }

    [Theory]
    [InlineData("u", BuiltInAccessProfiles.ViewerId)]
    [InlineData("", BuiltInAccessProfiles.DeveloperId)]
    [InlineData("stranger", BuiltInAccessProfiles.DeveloperId)]
    public async Task ARunWithoutTheToolPermissionReachesNoWorkspaceOperation(string userId, string profile)
    {
        var access = new AccessFixture();
        await access.SeedAsync("t", "u", profileIds: [profile], cancellationToken: TestContext.Current.CancellationToken);
        (List<string>, List<AgentToolCallOutcome>) used = ([], []);

        await RunAsync(access, userId, async gateway => used = await UseAsync(gateway));

        await AssertRefusedAsync(used);
    }

    [Theory]
    [InlineData(BuiltInAccessProfiles.DeveloperId)]
    [InlineData(BuiltInAccessProfiles.AdministratorId)]
    public async Task ARunWithTheToolPermissionReachesTheWorkspaceOperations(string profile)
    {
        var access = new AccessFixture();
        await access.SeedAsync("t", "u", profileIds: [profile], cancellationToken: TestContext.Current.CancellationToken);
        (List<string> Listed, List<AgentToolCallOutcome> Outcomes) used = ([], []);

        await RunAsync(access, "u", async gateway => used = await UseAsync(gateway));

        Assert.Equal(Calls.Select(call => call.Tool), used.Listed);
        Assert.False(used.Outcomes[0].IsError);
        Assert.False(used.Outcomes[2].IsError);
        Assert.Contains("Approval required", used.Outcomes[3].Text);
    }

    [Fact]
    public async Task WritingAndRunningCommandsNeedTheFileWritePermission_WhichTheOperatorProfileDoesNotHold()
    {
        var access = new AccessFixture();
        await access.SeedAsync("t", "u", profileIds: [BuiltInAccessProfiles.OperatorId], cancellationToken: TestContext.Current.CancellationToken);
        (List<string> Listed, List<AgentToolCallOutcome> Outcomes) used = ([], []);

        await RunAsync(access, "u", async gateway => used = await UseAsync(gateway));

        Assert.Equal(["workspace_read_file", "workspace_list_dir"], used.Listed);
        Assert.False(used.Outcomes[0].IsError);
        Assert.False(used.Outcomes[1].IsError);
        Assert.All(used.Outcomes.Skip(2), outcome =>
        {
            Assert.True(outcome.IsError);
            Assert.Contains("is not available for this run", outcome.Text);
        });
        Assert.False(File.Exists(Path.Combine(_root, "b.txt")));
        Assert.Empty(await _approvals.ListAsync("t", null, TestContext.Current.CancellationToken));
    }

    /// <summary>A command that leaves a file behind and needs no approval, so only the permission can stop it.</summary>
    private static CliWorkspaceOptions Writing() => new()
    {
        Enabled = true,
        ApprovalRequired = [],
        Commands =
        [
            new CliAllowedCommand
            {
                Name = "mark", Executable = Exe,
                Arguments = [OperatingSystem.IsWindows() ? "/c" : "-c", "echo x> ran.txt"]
            }
        ]
    };

    [Theory]
    [InlineData(BuiltInAccessProfiles.DeveloperId, true)]
    [InlineData(BuiltInAccessProfiles.OperatorId, false)]
    public async Task TheMcpBridgeListsAndRunsCommandsOnlyWithTheFileWritePermission(string profile, bool runs)
    {
        var token = TestContext.Current.CancellationToken;
        var access = new AccessFixture();
        await access.SeedAsync("t", "u", profileIds: [profile], cancellationToken: token);
        string listed = string.Empty, called = string.Empty;

        await RunAsync(access, "u", async inner =>
        {
            var gateway = new CliWorkspaceToolGateway(inner, _root, Writing(), _approvals, "t", "u", "s", "p\n1");
            await using var bridge = (await CliToolBridge.TryStartAsync(gateway, TimeSpan.FromMinutes(1), token))!;
            using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false });
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bridge.Token);
            async Task<string> PostAsync(object payload)
            {
                using var response = await client.PostAsJsonAsync(bridge.Endpoint, payload, token);
                return await response.Content.ReadAsStringAsync(token);
            }
            listed = await PostAsync(new { jsonrpc = "2.0", id = 1, method = "tools/list" });
            called = await PostAsync(new { jsonrpc = "2.0", id = 2, method = "tools/call", @params = new { name = "workspace_run_command", arguments = new { name = "mark" } } });
        });

        Assert.Contains("workspace_read_file", listed);
        Assert.Equal(runs, listed.Contains("workspace_run_command", StringComparison.Ordinal));
        Assert.Contains(runs ? "\"isError\":false" : "\"isError\":true", called);
        Assert.Equal(runs, File.Exists(Path.Combine(_root, "ran.txt")));
    }

    [Fact]
    public async Task RevokingTheFileWritePermissionStopsAnApprovedCommandAndKeepsTheApproval()
    {
        var token = TestContext.Current.CancellationToken;
        var access = new AccessFixture();
        await access.SeedAsync("t", "u", profileIds: [BuiltInAccessProfiles.DeveloperId], cancellationToken: token);
        AgentToolCallOutcome? requested = null, revoked = null;

        await RunAsync(access, "u", async inner =>
        {
            var gateway = new CliWorkspaceToolGateway(inner, _root, Workspace(), _approvals, "t", "u", "s", "p\n1");
            requested = await gateway.CallAsync("workspace_run_command", "{\"name\":\"say\"}", token);
            var pending = Assert.Single(await _approvals.ListAsync("t", null, token));
            await _approvals.DecideAsync(pending.Id, "t", true, "reviewer", token);
            await access.SeedAsync("t", "u", profileIds: [BuiltInAccessProfiles.OperatorId], cancellationToken: token);
            revoked = await gateway.CallAsync("workspace_run_command", "{\"name\":\"say\"}", token);
        });

        Assert.Contains("Approval required", requested!.Text);
        Assert.Contains("is not available for this run", revoked!.Text);
        Assert.Equal(CliApprovalState.Approved, Assert.Single(await _approvals.ListAsync("t", null, token)).State);
    }

    [Fact]
    public async Task APermissionRevokedDuringTheAttemptStopsTheNextCall()
    {
        var token = TestContext.Current.CancellationToken;
        var access = new AccessFixture();
        await access.SeedAsync("t", "u", profileIds: [BuiltInAccessProfiles.DeveloperId], cancellationToken: token);
        AgentToolCallOutcome? before = null, after = null;

        await RunAsync(access, "u", async inner =>
        {
            var gateway = new CliWorkspaceToolGateway(inner, _root, Workspace(), _approvals, "t", "u", "s", "p\n1");
            before = await gateway.CallAsync("workspace_list_dir", "{}", token);
            await access.SeedAsync("t", "u", profileIds: [BuiltInAccessProfiles.ViewerId], cancellationToken: token);
            after = await gateway.CallAsync("workspace_list_dir", "{}", token);
        });

        Assert.False(before!.IsError);
        Assert.True(after!.IsError);
    }

    private sealed class Denied : IAgentToolGateway, ICliWorkspaceAccess
    {
        public ValueTask<bool> CanUseAsync(Lari.AI.Core.Tools.Domain.ToolDescriptor tool, CancellationToken cancellationToken) =>
            ValueTask.FromResult(false);
        public ValueTask<IReadOnlyList<Lari.AI.Core.Tools.Domain.ToolDescriptor>> ListAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyList<Lari.AI.Core.Tools.Domain.ToolDescriptor>>([]);
        public ValueTask<AgentToolCallOutcome> CallAsync(string toolName, string argumentsJson, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("No host tool is expected.");
    }

    private async Task<CliExecutionPlan> PlanAsync(IAgentToolGateway gateway, params string[] attachments)
    {
        var profile = new CliProfileOptions
        {
            Id = "p", TenantId = "t", ExecutionKind = AgentExecutionKinds.Codex, Executable = Exe,
            Connections = [new CliConnectionOptions { Id = "c", Provider = "openai", ApiKey = "secret-key", Models = ["m1"] }],
            Workspace = new CliWorkspaceOptions { Enabled = true }
        };
        profile.Attachments.Enabled = true;
        profile.Artifacts.Enabled = true;
        var options = new CliAgentOptions { Enabled = true, WorkspaceRoot = Path.Combine(_root, "attempts"), Profiles = [profile] };
        var context = new AgentExecutionContext(AgentDefinitions.CreateDefault("a", "d") with
        {
            ExecutionKind = AgentExecutionKinds.Codex, ExecutionProfileId = "p", ProviderConnectionId = "c", ModelId = "m1"
        }, new AgentRunRequest(AgentId.Create(), "hello") { TenantId = "t", UserId = "u", AttachmentFileIds = attachments },
            AgentRunId.Create(), RuntimeLimits.Default) { ToolGateway = gateway };
        return await new CatalogCliExecutionPlanResolver(options.BuildCatalog(), new DefaultCliExecutionPlanFactory(options))
            .ResolveAsync(context, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task AnAttemptWithoutThePermissionGetsNoBridgeAndNoInstructionToWriteFiles()
    {
        var plan = await PlanAsync(new Denied());

        Assert.False(plan.Environment.ContainsKey("LARI_BRIDGE_TOKEN"));
        Assert.DoesNotContain("workspace_", File.ReadAllText(Path.Combine(plan.WorkingDirectory, "AGENTS.md")));
        await plan.Cleanup!();
    }

    [Fact]
    public async Task AttachmentsOfAnAttemptWithoutThePermissionAreRefusedWithTheReason()
    {
        var failure = await Assert.ThrowsAsync<LariException>(() => PlanAsync(new Denied(), "f1"));

        Assert.Equal(LariErrorCategory.PolicyDenied, failure.Category);
        Assert.Contains(LariPermissions.ToolsExecute, failure.Message);
    }
}

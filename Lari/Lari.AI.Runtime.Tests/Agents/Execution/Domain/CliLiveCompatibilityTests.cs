using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Agents.Execution.Cli;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>
/// Compatibility checks against installed CLIs. They are skipped unless <c>LARI_CLI_LIVE=1</c> and the executable
/// variable for the kind is set (<c>LARI_CLI_CLAUDE</c>, <c>LARI_CLI_CODEX</c>, <c>LARI_CLI_OPENCODE</c>), and they
/// use a deliberately invalid key: what they prove is that the generated arguments and configuration are accepted and
/// that the CLI reaches the MCP bridge, not that a model answers.
/// </summary>
public sealed class CliLiveCompatibilityTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lari-live-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch (IOException) { }
    }

    private sealed class CountingGateway : IAgentToolGateway
    {
        public int Lists;
        public ValueTask<IReadOnlyList<ToolDescriptor>> ListAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Lists);
            return ValueTask.FromResult<IReadOnlyList<ToolDescriptor>>([new ToolDescriptor("echo_thing", "echoes", [])]);
        }
        public ValueTask<AgentToolCallOutcome> CallAsync(string toolName, string argumentsJson, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new AgentToolCallOutcome("c", toolName, "ok", false));
    }

    [Theory]
    [InlineData(AgentExecutionKinds.ClaudeCode, "anthropic", "LARI_CLI_CLAUDE", "claude-sonnet-5-5")]
    [InlineData(AgentExecutionKinds.Codex, "openai", "LARI_CLI_CODEX", "gpt-5.5")]
    [InlineData(AgentExecutionKinds.OpenCode, "anthropic", "LARI_CLI_OPENCODE", "claude-sonnet-5-5")]
    public async Task InstalledCliAcceptsGeneratedConfigurationAndReachesTheBridge(
        string kind, string provider, string executableVariable, string model)
    {
        var executable = Environment.GetEnvironmentVariable(executableVariable);
        Assert.SkipUnless(Environment.GetEnvironmentVariable("LARI_CLI_LIVE") == "1" && !string.IsNullOrEmpty(executable),
            "Set LARI_CLI_LIVE=1 and " + executableVariable + " to run against an installed CLI.");

        var options = new CliAgentOptions
        {
            Enabled = true,
            WorkspaceRoot = _root,
            TimeoutSeconds = 120,
            Profiles =
            [
                new CliProfileOptions
                {
                    Id = "p", TenantId = "t", ExecutionKind = kind, Executable = executable,
                    Connections = [new CliConnectionOptions { Id = "c", Provider = provider, ApiKey = "invalid-key-for-compatibility-test", Models = [model] }]
                }
            ]
        };
        var gateway = new CountingGateway();
        var context = new AgentExecutionContext(
            AgentDefinitions.CreateDefault("a", "d") with
            {
                ExecutionKind = kind, ExecutionProfileId = "p", ProviderConnectionId = "c", ModelId = model, SystemPrompt = "be brief"
            },
            new AgentRunRequest(AgentId.Create(), "hello") { TenantId = "t" }, AgentRunId.Create(), RuntimeLimits.Default)
        { ToolGateway = gateway };
        var resolver = new CatalogCliExecutionPlanResolver(options.BuildCatalog(), new DefaultCliExecutionPlanFactory(options));
        var backend = new CliAgentExecutionBackend(kind, new CliExecutionRunner(new CliProcessSupervisor()), resolver);

        // A rejected key ends the attempt with the generic provider error; any other failure is a compatibility problem.
        var error = await Assert.ThrowsAsync<LariException>(async () =>
        {
            await foreach (var _ in backend.ExecuteAsync(context, TestContext.Current.CancellationToken)) { }
        });
        Assert.Equal(LariErrorCategory.ProviderError, error.Category);
        Assert.True(gateway.Lists >= 1, $"{kind} never asked the bridge for its tools.");
        Assert.Empty(Directory.Exists(_root) ? Directory.GetDirectories(_root) : []);
    }
}

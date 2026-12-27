using System.ComponentModel;
using System.Runtime.CompilerServices;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Execution;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Identity.Authorization;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>The model that called a tool which exceeded its time limit reads that it timed out.</summary>
public sealed class ToolTimeoutModelMessageTests
{
    private const string TenantId = "tenant-a";
    private const string UserId = "user-a";
    private const string Expected = "Error: The tool timed out: it did not answer within 0.1 seconds.";

    private sealed class SlowTool
    {
        [Description("Never answers in time.")]
        [LariTool("slow_tool")]
        public async Task<string> Run(CancellationToken cancellationToken)
        {
            await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
            return "late";
        }
    }

    private sealed class Backend(Func<AgentExecutionContext, Task> script) : IAgentExecutionBackend
    {
        public string ExecutionKind => AgentExecutionKinds.Codex;

        public async IAsyncEnumerable<string> ExecuteAsync(AgentExecutionContext context,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await script(context);
            yield return "done";
        }
    }

    private static async Task<List<AgentRunEvent>> RunAsync(
        string executionKind, Faults.ScriptedChatClient? client = null, Func<AgentExecutionContext, Task>? script = null)
    {
        var token = TestContext.Current.CancellationToken;
        var agent = AgentDefinitions.CreateDefault("agent", "d") with
        {
            TenantId = TenantId,
            ExecutionKind = executionKind,
            Tools = [new ToolDescriptor("slow_tool", "declared", [])]
        };
        var registry = new InMemoryToolRegistry();
        var slow = new SlowTool();
        await registry.RegisterAsync(slow.GetType(), slow, cancellationToken: token);
        var access = new Lari.AI.Runtime.Tests.Shared.AccessFixture();
        await access.SeedAsync(TenantId, UserId, permissions: [LariPermissions.ToolsExecute], cancellationToken: token);
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: new InMemoryAgentRegistry([agent]), runStore: new InMemoryRunStore(), toolRegistry: registry,
            authorizationService: new DefaultAuthorizationService(access.Resolver),
            chatClientProvider: client is null ? null : new DefaultChatClientProvider(client),
            runtimeLimits: new RuntimeLimits(MaxIndividualToolDuration: TimeSpan.FromMilliseconds(100)),
            executionBackends: script is null ? [] : [new Backend(script)]);

        var events = new List<AgentRunEvent>();
        await foreach (var evt in runtime.RunAsync(new AgentRunRequest(agent.Id, "go") { TenantId = TenantId, UserId = UserId }, token))
        {
            events.Add(evt);
        }

        return events;
    }

    [Fact]
    public async Task TheModelLoop_GivesTheModelTheTimeoutMessage()
    {
        var client = new Faults.ScriptedChatClient(
            [Faults.ScriptedTurn.Calls(("slow_tool", "call-1", null)), Faults.ScriptedTurn.Text("ok")]);

        var events = await RunAsync(AgentExecutionKinds.Lari, client);

        var result = Assert.Single(client.Requests[1].SelectMany(message => message.Contents).OfType<FunctionResultContent>());
        Assert.Equal(Expected, result.Result?.ToString());
        var failed = Assert.Single(events, evt => evt.Type == AgentRunEventType.ToolCallCompleted);
        Assert.Contains("timed out", failed.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnExternalCli_ReadsThatTheToolTimedOut()
    {
        AgentToolCallOutcome? outcome = null;

        await RunAsync(AgentExecutionKinds.Codex,
            script: async context => outcome = await context.ToolGateway!.CallAsync("slow_tool", "{}", TestContext.Current.CancellationToken));

        Assert.True(outcome!.IsError);
        Assert.Equal(Expected, outcome.Text);
    }
}

using System.ComponentModel;
using System.Runtime.CompilerServices;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Skills.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Execution;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Identity.Authorization;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Skills.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>An external CLI that can search memory is told to do so before answering that it does not know something.</summary>
public sealed class CliMemoryInstructionTests
{
    private const string TenantId = "tenant-a";
    private const string UserId = "user-a";

    private sealed class MemorySearch
    {
        [Description("Searches memory.")]
        [LariTool("search_memory", RequiredPermissions = [LariPermissions.ToolsExecute])]
        public string Search() => "nothing";
    }

    private sealed class Backend : IAgentExecutionBackend
    {
        public string? SystemPrompt { get; private set; }
        public IReadOnlyList<string> Tools { get; private set; } = [];
        public string ExecutionKind => AgentExecutionKinds.ClaudeCode;

        public async IAsyncEnumerable<string> ExecuteAsync(AgentExecutionContext context,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            SystemPrompt = context.Agent.SystemPrompt;
            Tools = (await context.ToolGateway!.ListAsync(cancellationToken)).Select(tool => tool.Name).ToArray();
            yield return "done";
        }
    }

    private static async Task<Backend> RunAsync(bool declared, string[]? preActivatedTools = null, bool permitted = true)
    {
        var token = TestContext.Current.CancellationToken;
        var skills = preActivatedTools is null
            ? []
            : new[]
            {
                new SkillDefinition
                {
                    TenantId = string.Empty, Key = "skill.memory", Description = "d", Instructions = "Instructions.",
                    AllowedTools = preActivatedTools, Version = 1
                }
            };
        var agent = AgentDefinitions.CreateDefault("cli", "You help.",
            skillBindings: skills.Select(skill => new AgentSkillBinding(skill.Key) { PreActivated = true }).ToArray()) with
        {
            TenantId = TenantId,
            SystemPrompt = "You help.",
            ExecutionKind = AgentExecutionKinds.ClaudeCode,
            Tools = declared ? [new ToolDescriptor("search_memory", "declared", [])] : []
        };
        var registry = new InMemoryToolRegistry();
        var memory = new MemorySearch();
        await registry.RegisterAsync(memory.GetType(), memory, cancellationToken: token);
        var access = new Lari.AI.Runtime.Tests.Shared.AccessFixture();
        await access.SeedAsync(TenantId, UserId, permissions: permitted ? [LariPermissions.ToolsExecute] : [], cancellationToken: token);
        var backend = new Backend();
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: new InMemoryAgentRegistry([agent]), runStore: new InMemoryRunStore(), toolRegistry: registry,
            skillCatalog: new InMemorySkillCatalog(skills), skillActivationStore: new InMemorySkillActivationStore(),
            authorizationService: new DefaultAuthorizationService(access.Resolver),
            contextOptions: new RuntimeContextOptions { ToolExposureMode = ToolExposureMode.PermittedOnly },
            executionBackends: [backend]);

        await foreach (var _ in runtime.RunAsync(new AgentRunRequest(agent.Id, "go") { TenantId = TenantId, UserId = UserId }, token))
        {
        }

        return backend;
    }

    private static bool IsTold(Backend backend)
        => backend.SystemPrompt!.Contains(InMemoryAgentRuntime.MemorySearchInstruction, StringComparison.Ordinal);

    [Fact]
    public async Task ADeclaredMemorySearch_AddsTheInstructionAfterTheAgentsOwnPrompt()
    {
        var backend = await RunAsync(declared: true);

        Assert.Contains("search_memory", backend.Tools);
        Assert.Equal("You help.\n\n" + InMemoryAgentRuntime.MemorySearchInstruction, backend.SystemPrompt);
    }

    [Fact]
    public async Task WithoutTheTool_OrWithoutPermissionForIt_ThePromptIsTheAgentsOwn()
    {
        var undeclared = await RunAsync(declared: false);
        var denied = await RunAsync(declared: true, permitted: false);

        Assert.DoesNotContain("search_memory", denied.Tools);
        Assert.Equal("You help.", undeclared.SystemPrompt);
        Assert.Equal("You help.", denied.SystemPrompt);
    }

    [Theory]
    [InlineData("search_memory", true)]
    [InlineData("another_tool", false)]
    public async Task APreActivatedSkill_BringsTheInstructionOnlyWhenItGrantsTheSearch(string granted, bool expected)
        => Assert.Equal(expected, IsTold(await RunAsync(declared: false, preActivatedTools: [granted])));
}

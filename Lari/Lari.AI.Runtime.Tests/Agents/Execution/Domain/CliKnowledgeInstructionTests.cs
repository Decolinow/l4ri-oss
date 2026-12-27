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

/// <summary>An external CLI whose agent has knowledge collections can search them and is told which ones, as the model loop does.</summary>
public sealed class CliKnowledgeInstructionTests
{
    private const string TenantId = "tenant-a";
    private const string UserId = "user-a";

    private sealed class KnowledgeTools
    {
        [Description("Searches a collection.")]
        [LariTool("search_knowledge_base", RequiredPermissions = [LariPermissions.ToolsExecute])]
        public string Search() => "nothing";

        [Description("Searches a document.")]
        [LariTool("search_document", RequiredPermissions = [LariPermissions.ToolsExecute])]
        public string Document() => "nothing";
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

    private static async Task<Backend> RunAsync(string[] knowledgeBases, bool permitted = true)
    {
        var token = TestContext.Current.CancellationToken;
        var agent = AgentDefinitions.CreateDefault("cli", "You help.") with
        {
            TenantId = TenantId,
            SystemPrompt = "You help.",
            ExecutionKind = AgentExecutionKinds.ClaudeCode,
            KnowledgeBases = knowledgeBases
        };
        var registry = new InMemoryToolRegistry();
        var tools = new KnowledgeTools();
        await registry.RegisterAsync(tools.GetType(), tools, cancellationToken: token);
        var access = new Lari.AI.Runtime.Tests.Shared.AccessFixture();
        await access.SeedAsync(TenantId, UserId, permissions: permitted ? [LariPermissions.ToolsExecute] : [], cancellationToken: token);
        var backend = new Backend();
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: new InMemoryAgentRegistry([agent]), runStore: new InMemoryRunStore(), toolRegistry: registry,
            authorizationService: new DefaultAuthorizationService(access.Resolver),
            contextOptions: new RuntimeContextOptions { ToolExposureMode = ToolExposureMode.PermittedOnly },
            executionBackends: [backend]);

        await foreach (var _ in runtime.RunAsync(new AgentRunRequest(agent.Id, "go") { TenantId = TenantId, UserId = UserId }, token))
        {
        }

        return backend;
    }

    [Fact]
    public async Task AnAgentWithCollections_OffersTheSearchToolsWithoutDeclaringThem_AndNamesTheCollections()
    {
        var backend = await RunAsync(["Zephyr docs", "Cafeteria"]);

        Assert.Contains("search_knowledge_base", backend.Tools);
        Assert.Contains("search_document", backend.Tools);
        Assert.StartsWith("You help.\n\nAuthorized shared knowledge collections: Zephyr docs, Cafeteria.", backend.SystemPrompt);
    }

    [Fact]
    public async Task AnAgentWithoutCollections_OffersNoKnowledgeToolsAndKeepsItsPrompt()
    {
        var backend = await RunAsync([]);

        Assert.DoesNotContain("search_knowledge_base", backend.Tools);
        Assert.Equal("You help.", backend.SystemPrompt);
    }

    [Fact]
    public async Task WithoutTheToolPermission_TheSearchIsNotOfferedAndThePromptIsTheAgentsOwn()
    {
        var backend = await RunAsync(["Zephyr docs"], permitted: false);

        Assert.DoesNotContain("search_knowledge_base", backend.Tools);
        Assert.Equal("You help.", backend.SystemPrompt);
    }
}

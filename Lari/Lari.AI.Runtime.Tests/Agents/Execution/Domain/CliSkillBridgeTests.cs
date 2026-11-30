using System.ComponentModel;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Skills.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Execution;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Identity.Authorization;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Skills.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.BuiltIn;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>Catalog skills are projected to CLI agents through the bridge's gateway.</summary>
public sealed class CliSkillBridgeTests
{
    private const string TenantId = "tenant-a";
    private const string UserId = "user-a";

    private sealed class InvoiceTool
    {
        [Description("Searches invoices.")]
        [LariTool("search_invoices")]
        public string Search() => "no matches";

        [Description("Deletes an invoice.")]
        [LariTool("delete_invoices", Risk = ToolRisk.Write)]
        public string Delete() => "deleted";
    }

    private sealed class ScriptedBackend(Func<IAgentToolGateway, Task> script) : IAgentExecutionBackend
    {
        public string ExecutionKind => AgentExecutionKinds.Codex;
        public async IAsyncEnumerable<string> ExecuteAsync(AgentExecutionContext context,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await script(context.ToolGateway!);
            yield return "done";
        }
    }

    private static async Task<IReadOnlyList<AgentRunEvent>> RunAsync(
        Func<IAgentToolGateway, Task> script, IReadOnlyList<string>? toolOverride = null, bool bindSkill = true)
    {
        var token = TestContext.Current.CancellationToken;
        var skill = new SkillDefinition
        {
            TenantId = string.Empty,
            Key = "finance.reconcile",
            Description = "Use when reconciling statements.",
            Instructions = "Search invoices then match them.",
            AllowedTools = ["search_invoices", "delete_invoices"]
        };
        var catalog = new InMemorySkillCatalog([skill]);
        var activation = new InMemorySkillActivationStore();
        var runStore = new InMemoryRunStore();
        var agent = AgentDefinitions.CreateDefault("cli-agent", "d",
            skillBindings: bindSkill ? [new AgentSkillBinding(skill.Key) { ToolOverride = toolOverride }] : []) with
        {
            TenantId = TenantId,
            ExecutionKind = AgentExecutionKinds.Codex,
            // The CLI agent declares one plain tool as well, so the gateway exists even without skills.
            Tools = [new ToolDescriptor("search_invoices_declared", "declared", [])]
        };
        var agentRegistry = new InMemoryAgentRegistry([agent]);
        var registry = new InMemoryToolRegistry();
        await registry.RegisterAsync(new SkillTools(catalog, activation, runStore, agentRegistry), cancellationToken: token);
        var invoices = new InvoiceTool();
        await registry.RegisterAsync(invoices.GetType(), invoices, cancellationToken: token);

        var access = new Lari.AI.Runtime.Tests.Shared.AccessFixture();
        await access.SeedAsync(TenantId, UserId, permissions: [LariPermissions.ToolsExecute], cancellationToken: token);

        var runtime = new InMemoryAgentRuntime(
            agentRegistry: agentRegistry, runStore: runStore, toolRegistry: registry, skillCatalog: catalog,
            skillActivationStore: activation, sessionStore: new InMemoryChatStore(),
            authorizationService: new DefaultAuthorizationService(access.Resolver),
            executionBackends: [new ScriptedBackend(script)]);

        return await runtime.RunAsync(new AgentRunRequest(agent.Id, "go") { TenantId = TenantId, UserId = UserId }, token)
            .ToListAsync(cancellationToken: token);
    }

    private static async Task<List<string>> Names(IAgentToolGateway gateway) =>
        (await gateway.ListAsync(TestContext.Current.CancellationToken)).Select(t => t.Name).ToList();

    [Fact]
    public async Task SkillToolsAreOfferedAndTheSkillsOwnToolsStayHiddenUntilItIsRead()
    {
        var token = TestContext.Current.CancellationToken;
        List<string> before = [], after = [];
        AgentToolCallOutcome? early = null, read = null, late = null;
        var events = await RunAsync(async gateway =>
        {
            before = await Names(gateway);
            early = await gateway.CallAsync("search_invoices", "{}", token);
            read = await gateway.CallAsync("read_skill", "{\"key\":\"finance.reconcile\"}", token);
            after = await Names(gateway);
            late = await gateway.CallAsync("search_invoices", "{}", token);
        });

        Assert.Contains("search_skills", before);
        Assert.Contains("read_skill", before);
        Assert.DoesNotContain("search_invoices", before);
        Assert.True(early!.IsError);
        Assert.False(read!.IsError);
        Assert.Equal("Search invoices then match them.", read.Text);
        Assert.Contains("search_invoices", after);
        Assert.DoesNotContain("delete_invoices", after); // not read-only, so never offered through the bridge
        Assert.False(late!.IsError);
        var activated = Assert.Single(events, e => e.Type == AgentRunEventType.SkillActivated);
        Assert.Contains("finance.reconcile", activated.Message);
    }

    [Fact]
    public async Task BindingOverrideNarrowsWhatTheSkillGrants()
    {
        List<string> after = [];
        await RunAsync(async gateway =>
        {
            await gateway.CallAsync("read_skill", "{\"key\":\"finance.reconcile\"}", TestContext.Current.CancellationToken);
            after = await Names(gateway);
        }, toolOverride: ["delete_invoices"]);

        Assert.DoesNotContain("search_invoices", after);
    }

    [Fact]
    public async Task UnboundSkillCannotBeReadAndSearchPublishesAnEvent()
    {
        var token = TestContext.Current.CancellationToken;
        AgentToolCallOutcome? unbound = null, search = null;
        var events = await RunAsync(async gateway =>
        {
            unbound = await gateway.CallAsync("read_skill", "{\"key\":\"other.skill\"}", token);
            search = await gateway.CallAsync("search_skills", "{\"query\":\"reconciling\"}", token);
        });

        Assert.Equal("That skill is not available for this agent.", unbound!.Text);
        Assert.Contains("finance.reconcile", search!.Text);
        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.SkillActivated);
        Assert.Single(events, e => e.Type == AgentRunEventType.SkillSearchPerformed);
    }

    [Fact]
    public async Task WithoutBindingsNoSkillToolsAreOffered()
    {
        List<string> names = [];
        await RunAsync(async gateway => names = await Names(gateway), bindSkill: false);
        Assert.DoesNotContain("read_skill", names);
        Assert.DoesNotContain("search_skills", names);
    }
}

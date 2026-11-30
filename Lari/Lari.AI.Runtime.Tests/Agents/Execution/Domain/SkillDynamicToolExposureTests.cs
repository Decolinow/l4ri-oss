using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Skills.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Identity.Authorization;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Skills.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.BuiltIn;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Moq;
using System.ComponentModel;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>
/// Covers the skill-activation behavior: reading a skill must
/// expand the tool metadata sent to the model on the *next* turn, and only
/// ever to tools the agent/tenant/user was already authorized to use.
/// search_skills/read_skill require <see cref="LariPermissions.ToolsExecute"/>
/// (same convention as the built-in RAG tools), so every harness here seeds
/// an authorized user with that permission unless the test is specifically
/// exercising a missing-permission denial.
/// </summary>
public sealed class SkillDynamicToolExposureTests
{
    private const string TenantId = "tenant-a";
    private const string UserId = "user-a";

    private static SkillDefinition ReconcileSkill(params string[] allowedTools) => new()
    {
        TenantId = string.Empty,
        Key = "finance.reconcile",
        Description = "Use when the user asks to reconcile a bank statement.",
        Instructions = "Call read_bank_statement then match invoices.",
        AllowedTools = allowedTools,
    };

    [Fact]
    public async Task UnreadSkill_ContributesNoToolsToTheFirstModelCall()
    {
        var capturedToolNames = new List<HashSet<string>>();
        var client = ChatClientReturningSequence(
            capturedToolNames,
            new ChatResponse(new ChatMessage(ChatRole.Assistant, "Done.")));

        var harness = await BuildHarnessAsync(
            ReconcileSkill("search_invoices"),
            client,
            extraTools: [new InvoiceTool()]);

        await harness.RunAsync("Reconcile the statement.");

        var toolNames = capturedToolNames[0];
        Assert.Contains(SkillTools.SearchSkillsToolName, toolNames);
        Assert.Contains(SkillTools.ReadSkillToolName, toolNames);
        Assert.DoesNotContain("search_invoices", toolNames);
    }

    [Fact]
    public async Task ReadingASkill_AddsItsAllowedToolsToTheNextModelCall()
    {
        var capturedToolNames = new List<HashSet<string>>();
        var client = ChatClientReturningSequence(
            capturedToolNames, ReadSkillCallResponse("finance.reconcile"), FinalResponse());

        var harness = await BuildHarnessAsync(
            ReconcileSkill("search_invoices"),
            client,
            extraTools: [new InvoiceTool()]);

        await harness.RunAsync("Reconcile the statement.");

        Assert.Equal(2, capturedToolNames.Count);
        Assert.DoesNotContain("search_invoices", capturedToolNames[0]);
        Assert.Contains("search_invoices", capturedToolNames[1]);
    }

    [Fact]
    public async Task ReadingASkill_PublishesSkillActivatedEvent()
    {
        var capturedToolNames = new List<HashSet<string>>();
        var client = ChatClientReturningSequence(
            capturedToolNames, ReadSkillCallResponse("finance.reconcile"), FinalResponse());

        var harness = await BuildHarnessAsync(
            ReconcileSkill("search_invoices"),
            client,
            extraTools: [new InvoiceTool()]);

        var events = await harness.RunAsync("Reconcile the statement.");

        var activated = Assert.Single(events, evt => evt.Type == AgentRunEventType.SkillActivated);
        Assert.Contains("finance.reconcile", activated.Message);
    }

    [Fact]
    public async Task ReadingASkill_WithToolOverride_GrantsOnlyTheIntersection()
    {
        var capturedToolNames = new List<HashSet<string>>();
        var client = ChatClientReturningSequence(
            capturedToolNames, ReadSkillCallResponse("finance.reconcile"), FinalResponse());

        var harness = await BuildHarnessAsync(
            ReconcileSkill("search_invoices", "delete_invoices"),
            client,
            extraTools: [new InvoiceTool()],
            toolOverride: ["search_invoices"]);

        await harness.RunAsync("Reconcile the statement.");

        var toolNames = capturedToolNames[1];
        Assert.Contains("search_invoices", toolNames);
        Assert.DoesNotContain("delete_invoices", toolNames);
    }

    [Fact]
    public async Task ReadingASkill_NeverGrantsAToolTheUserIsNotAuthorizedFor()
    {
        var capturedToolNames = new List<HashSet<string>>();
        var client = ChatClientReturningSequence(
            capturedToolNames, ReadSkillCallResponse("finance.reconcile"), FinalResponse());

        // Grants lari.tools.execute (so read_skill itself can run) but not
        // invoices.search (so the skill-declared tool must still be denied
        // at exposure time even though read_skill succeeded).
        var harness = await BuildHarnessAsync(
            ReconcileSkill("secure_search_invoices"),
            client,
            extraTools: [new SecureInvoiceTool()],
            userPermissions: [LariPermissions.ToolsExecute],
            contextOptions: new RuntimeContextOptions { ToolExposureMode = ToolExposureMode.PermittedOnly });

        await harness.RunAsync("Reconcile the statement.");

        Assert.Equal(2, capturedToolNames.Count);
        Assert.DoesNotContain("secure_search_invoices", capturedToolNames[1]);
    }

    private sealed record Harness(InMemoryAgentRuntime Runtime, AgentDefinition Agent)
    {
        public async Task<IReadOnlyList<AgentRunEvent>> RunAsync(string input)
            => await Runtime.RunAsync(
                new AgentRunRequest(Agent.Id, input) { TenantId = TenantId, UserId = UserId },
                TestContext.Current.CancellationToken)
                .ToListAsync(cancellationToken: TestContext.Current.CancellationToken);
    }

    private static async Task<Harness> BuildHarnessAsync(
        SkillDefinition skill,
        Mock<IChatClient> client,
        IReadOnlyList<object> extraTools,
        IReadOnlyList<string>? toolOverride = null,
        IReadOnlyList<string>? userPermissions = null,
        RuntimeContextOptions? contextOptions = null)
    {
        var toolRegistry = new InMemoryToolRegistry();
        var runStore = new InMemoryRunStore();
        var skillCatalog = new InMemorySkillCatalog([skill]);
        var skillActivationStore = new InMemorySkillActivationStore();

        var agent = AgentDefinitions.CreateDefault(
            "finance-agent",
            "Handles finance requests.",
            skillBindings: [new AgentSkillBinding(skill.Key) { ToolOverride = toolOverride }]) with
        {
            TenantId = TenantId
        };
        var agentRegistry = new InMemoryAgentRegistry([agent]);

        await toolRegistry.RegisterAsync(
            new SkillTools(skillCatalog, skillActivationStore, runStore, agentRegistry),
            cancellationToken: TestContext.Current.CancellationToken);
        foreach (var tool in extraTools)
        {
            await toolRegistry.RegisterAsync(
                tool.GetType(), tool, cancellationToken: TestContext.Current.CancellationToken);
        }

        var access = new Lari.AI.Runtime.Tests.Shared.AccessFixture();
        await access.SeedAsync(TenantId, UserId, permissions: userPermissions ?? [LariPermissions.ToolsExecute], cancellationToken: TestContext.Current.CancellationToken);

        var runtime = new InMemoryAgentRuntime(
            agentRegistry: agentRegistry,
            runStore: runStore,
            toolRegistry: toolRegistry,
            chatClientProvider: new DefaultChatClientProvider(client.Object),
            skillCatalog: skillCatalog,
            skillActivationStore: skillActivationStore,
            authorizationService: new DefaultAuthorizationService(access.Resolver),
            contextOptions: contextOptions);

        return new Harness(runtime, agent);
    }


    private static ChatResponse ReadSkillCallResponse(string skillKey)
    {
        var message = new ChatMessage(ChatRole.Assistant, (string?)null);
        message.Contents.Add(new FunctionCallContent(
            "call-read", SkillTools.ReadSkillToolName, new Dictionary<string, object?> { ["key"] = skillKey }));
        return new ChatResponse(message) { FinishReason = ChatFinishReason.ToolCalls };
    }

    private static ChatResponse FinalResponse()
        => new(new ChatMessage(ChatRole.Assistant, "Reconciled."));

    private static HashSet<string> ToolNames(ChatOptions options)
        => (options.Tools?.OfType<AIFunction>().Select(function => function.Name) ?? [])
            .ToHashSet(StringComparer.Ordinal);

    private static Mock<IChatClient> ChatClientReturningSequence(
        List<HashSet<string>> capturedToolNames, params ChatResponse[] responses)
    {
        var client = new Mock<IChatClient>();
        var callIndex = 0;
        client.Setup(candidate => candidate.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<ChatMessage> _, ChatOptions options, CancellationToken _) =>
            {
                capturedToolNames.Add(ToolNames(options));
                var response = responses[Math.Min(callIndex, responses.Length - 1)];
                callIndex++;
                return ToAsyncEnumerable(response);
            });
        return client;
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> ToAsyncEnumerable(ChatResponse response)
    {
        var message = response.Messages.FirstOrDefault();
        if (message != null)
        {
            yield return new ChatResponseUpdate
            {
                Role = message.Role,
                Contents = message.Contents,
                FinishReason = response.FinishReason
            };
        }

        await Task.Yield();
    }

    private sealed class InvoiceTool
    {
        [Description("Searches invoices.")]
        [LariTool("search_invoices")]
        public string Search() => "no matches";

        [Description("Deletes an invoice.")]
        [LariTool("delete_invoices")]
        public string Delete() => "deleted";
    }

    private sealed class SecureInvoiceTool
    {
        [Description("Searches invoices, permission protected.")]
        [LariTool("secure_search_invoices", RequiredPermissions = ["invoices.search"])]
        public string Search() => "no matches";
    }
}

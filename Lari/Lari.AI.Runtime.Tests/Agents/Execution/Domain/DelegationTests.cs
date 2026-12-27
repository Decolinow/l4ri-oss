using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Identity.Authorization;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Orchestration;
using Lari.AI.Runtime.Tools.Application;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>
/// Exercises agent-to-agent delegation (spec §14.4): a parent agent's model
/// requests a handoff to an allowed specialist, the child runs as a fully
/// correlated nested run, and depth/cycle limits are enforced before the
/// child ever executes.
/// </summary>
public class DelegationTests
{
    [Fact]
    public async Task RunAsync_WhenAlwaysExposesUnauthorizedTarget_DeniesBeforeChildStarts()
    {
        var access = new Lari.AI.Runtime.Tests.Shared.AccessFixture();
        await access.SeedAsync("tenant-a", "user-a", profileIds: ["developer"], cancellationToken: TestContext.Current.CancellationToken);

        var childAgent = AgentDefinitions.CreateDefault(
            "Restricted Specialist",
            "Requires a specialist role.",
            requiredRoles: ["Specialist"]) with
        { TenantId = "tenant-a" };
        var parentAgent = AgentDefinitions.CreateDefault(
            "Orchestrator",
            "Delegates to specialists.",
            delegationTargets: [childAgent.Id]) with
        { TenantId = "tenant-a" };

        var agentRegistry = new InMemoryAgentRegistry([parentAgent, childAgent]);
        var mockChatClient = new Mock<IChatClient>();
        var delegateFunctionName = "delegate_to_restricted_specialist";
        var delegationMessage = new ChatMessage(ChatRole.Assistant, (string?)null);
        delegationMessage.Contents.Add(new FunctionCallContent(
            "call_1",
            delegateFunctionName,
            new Dictionary<string, object?> { ["task"] = "Do the restricted part." }));
        var firstResponse = new ChatResponse(delegationMessage)
        {
            FinishReason = ChatFinishReason.ToolCalls
        };
        var secondResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "Could not delegate."));
        mockChatClient
            .SetupSequence(candidate => candidate.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns(ToAsyncEnumerable(firstResponse))
            .Returns(ToAsyncEnumerable(secondResponse));

        var authorization = new DefaultAuthorizationService(access.Resolver);
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: agentRegistry,
            chatClientProvider: new DefaultChatClientProvider(mockChatClient.Object),
            authorizationService: authorization,
            toolExposurePolicy: new DefaultToolExposurePolicy(
                authorization,
                new DefaultAgentAccessPolicy(access.Resolver)),
            contextOptions: new RuntimeContextOptions
            {
                ToolExposureMode = ToolExposureMode.Always
            });

        var events = await runtime.RunAsync(new AgentRunRequest(parentAgent.Id, "Start")
        {
            TenantId = "tenant-a",
            UserId = "user-a"
        }, TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains(events, candidate => candidate.Type == AgentRunEventType.ToolAuthorizationDenied);
        Assert.DoesNotContain(events, candidate =>
            candidate.Type == AgentRunEventType.RunStarted && candidate.RunId != events[0].RunId);
        Assert.Contains(events, candidate => candidate.Message.Contains("not permitted", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task TwoAgentsThatNormaliseToTheSameName_GetDistinctProviderSafeNames()
    {
        var orchestrator = AgentDefinitions.CreateDefault(
            "Orchestrator", "Routes work.", autoDelegateToAllAgents: true) with
        { TenantId = "tenant-a" };
        var accented = AgentDefinitions.CreateDefault("Équipe", "First.") with { TenantId = "tenant-a" };
        var plain = AgentDefinitions.CreateDefault("Equipe", "Second.") with { TenantId = "tenant-a" };
        var longName = AgentDefinitions.CreateDefault(new string('x', 200), "Long.") with { TenantId = "tenant-a" };

        var registry = new InMemoryAgentRegistry([orchestrator, accented, plain, longName]);
        var client = new Mock<IChatClient>();
        ChatOptions? firstOptions = null;
        client.Setup(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<ChatMessage>, ChatOptions, CancellationToken>((_, options, _) => firstOptions = options)
            .Returns(ToAsyncEnumerable(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Done."))));
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(client.Object),
            runtimeLimits: RuntimeLimits.Default with { MaxAutoDelegationTargets = 20 });

        await runtime.RunAsync(new AgentRunRequest(orchestrator.Id, "Start")
        {
            TenantId = "tenant-a"
        }, TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        var names = firstOptions!.Tools!.OfType<AIFunction>().Select(tool => tool.Name)
            .Where(name => name.StartsWith("delegate_to_", StringComparison.Ordinal)).ToArray();
        Assert.Equal(3, names.Length);
        Assert.Equal(3, names.Distinct(StringComparer.Ordinal).Count());
        Assert.All(names, name => Assert.Matches("^[a-zA-Z0-9_-]{1,64}$", name));
    }

    [Fact]
    public async Task RunAsync_WhenAutoDelegationIsEnabled_SeesNewEnabledTenantAgentWithoutDefinitionChange()
    {
        var orchestrator = AgentDefinitions.CreateDefault(
            "Orchestrator", "Routes work.", autoDelegateToAllAgents: true) with
        { TenantId = "tenant-a" };
        var newlyRegistered = AgentDefinitions.CreateDefault("New Specialist", "Handles new work.") with
        { TenantId = "tenant-a" };
        var otherTenant = AgentDefinitions.CreateDefault("Other Tenant", "Must stay isolated.") with
        { TenantId = "tenant-b" };
        var disabled = AgentDefinitions.CreateDefault("Disabled Specialist", "Must not be offered.") with
        { TenantId = "tenant-a", IsEnabled = false };

        var registry = new InMemoryAgentRegistry([orchestrator, newlyRegistered, otherTenant, disabled]);
        var client = new Mock<IChatClient>();
        ChatOptions? firstOptions = null;
        client.Setup(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<ChatMessage>, ChatOptions, CancellationToken>((_, options, _) => firstOptions = options)
            .Returns(ToAsyncEnumerable(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Done."))));

        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(client.Object),
            runtimeLimits: RuntimeLimits.Default with { MaxAutoDelegationTargets = 20 });

        await runtime.RunAsync(new AgentRunRequest(orchestrator.Id, "Start")
        {
            TenantId = "tenant-a"
        }, TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        var names = firstOptions!.Tools!.OfType<AIFunction>().Select(tool => tool.Name).ToArray();
        Assert.Contains("delegate_to_new_specialist", names);
        Assert.DoesNotContain(names, name => name.Contains("other_tenant", StringComparison.Ordinal));
        Assert.DoesNotContain(names, name => name.Contains("disabled_specialist", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_WhenModelDelegatesToAllowedAgent_RunsChildAndFeedsAnswerBack()
    {
        var childAgent = AgentDefinitions.CreateDefault("Specialist", "Handles specific tasks.");
        var parentAgent = AgentDefinitions.CreateDefault(
            "Orchestrator",
            "Delegates to specialists.",
            delegationTargets: [childAgent.Id]);

        var agentRegistry = new InMemoryAgentRegistry();
        agentRegistry.Register(parentAgent);
        agentRegistry.Register(childAgent);

        var mockChatClient = new Mock<IChatClient>();
        var delegateFunctionName = $"delegate_to_{childAgent.Name.ToLowerInvariant()}";
        var delegationCall = new FunctionCallContent(
            "call_1", delegateFunctionName, new Dictionary<string, object?> { ["task"] = "Summarize the report." });
        var parentFirstMessage = new ChatMessage(ChatRole.Assistant, (string?)null);
        parentFirstMessage.Contents.Add(delegationCall);
        var parentFirstResponse = new ChatResponse(parentFirstMessage) { FinishReason = ChatFinishReason.ToolCalls };

        var childResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "The report says X."));
        var parentSecondResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "Specialist says: The report says X."));

        mockChatClient
            .SetupSequence(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns(ToAsyncEnumerable(parentFirstResponse))
            .Returns(ToAsyncEnumerable(childResponse))
            .Returns(ToAsyncEnumerable(parentSecondResponse));

        var runtime = new InMemoryAgentRuntime(
            agentRegistry: agentRegistry,
            chatClientProvider: new DefaultChatClientProvider(mockChatClient.Object));

        var request = new AgentRunRequest(parentAgent.Id, "Please handle this.") { TenantId = string.Empty };

        var events = await runtime.RunAsync(request, TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains(events, e => e.Type == AgentRunEventType.DelegationStarted && e.RunId == events[0].RunId);
        Assert.Contains(events, e => e.Type == AgentRunEventType.DelegationCompleted && e.RunId == events[0].RunId);

        var childStarted = events.Single(e => e.Type == AgentRunEventType.RunStarted && e.RunId != events[0].RunId);
        Assert.Equal(events[0].RunId, childStarted.ParentRunId);
        Assert.Equal(events[0].RunId, childStarted.RootRunId);

        var childOutput = events.Single(e => e.Type == AgentRunEventType.OutputDeltaProduced
            && e.RunId == childStarted.RunId);
        var projectedChildOutput = Assert.Single(events, e => e.Type == AgentRunEventType.OutputDeltaProduced
            && e.RunId == events[0].RunId
            && e.SourceRunId == childStarted.RunId
            && e.AgentName == childAgent.Name);
        Assert.NotEqual(childOutput.EventId, projectedChildOutput.EventId);
        Assert.Contains(events, e => e.Type == AgentRunEventType.OutputDeltaProduced && e.Message.Contains("Specialist says"));
        Assert.Contains(events, e => e.Type == AgentRunEventType.RunCompleted && e.RunId == events[0].RunId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunAsync_WhenTheChildAnswerIsCutOff_TheDelegationSaysSo(bool cut)
    {
        var ct = TestContext.Current.CancellationToken;
        var child = AgentDefinitions.CreateDefault("Specialist", "Handles specific tasks.");
        var parent = AgentDefinitions.CreateDefault("Orchestrator", "Delegates to specialists.", delegationTargets: [child.Id]);
        var registry = new InMemoryAgentRegistry();
        registry.Register(parent);
        registry.Register(child);
        var seenByParent = new List<string?>();
        var client = new Mock<IChatClient>();
        var calls = 0;
        client
            .Setup(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<ChatMessage> messages, ChatOptions? _, CancellationToken _) =>
            {
                switch (++calls)
                {
                    case 1:
                        return ToAsyncEnumerable(CreateDelegationResponse("call_1", "delegate_to_specialist", "Summarize."));
                    case 2:
                        return ToAsyncEnumerable(new ChatResponse(new ChatMessage(ChatRole.Assistant, "The report says"))
                        {
                            FinishReason = cut ? ChatFinishReason.Length : ChatFinishReason.Stop
                        });
                    default:
                        seenByParent.Add(FindFunctionResult(messages, "call_1"));
                        return ToAsyncEnumerable(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Done.")));
                }
            });
        var runtime = new InMemoryAgentRuntime(agentRegistry: registry, chatClientProvider: new DefaultChatClientProvider(client.Object));

        var events = await runtime.RunAsync(new AgentRunRequest(parent.Id, "go") { TenantId = string.Empty }, ct).ToListAsync(ct);

        Assert.Equal(cut, DelegationCutOff(Assert.Single(events, e => e.Type == AgentRunEventType.DelegationCompleted)));
        Assert.Equal(cut, Assert.Single(seenByParent)!.Contains("cut off at the agent's output limit", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ResumeAsync_WhenTheResumedChildAnswerIsCutOff_TheDelegationSaysSo()
    {
        var ct = TestContext.Current.CancellationToken;
        var scenario = CreateApprovalDelegationScenario(childAnswerCutOff: true);
        var parentEvents = await scenario.Runtime.RunAsync(
            new AgentRunRequest(scenario.Parent.Id, "Please handle this.") { TenantId = string.Empty }, ct).ToListAsync(ct);
        var childRunId = parentEvents.First(e => e.Type == AgentRunEventType.RunStarted && e.RunId != parentEvents[0].RunId).RunId;

        await scenario.Runtime.ApproveToolAsync(childRunId, string.Empty, "call-secret", decidedBy: "approver-1", cancellationToken: ct);
        await scenario.Runtime.ResumeAsync(childRunId, string.Empty, ct).ToListAsync(ct);

        // The end of the delegation is published on the parent's own stream.
        var finished = new List<AgentRunEvent>();
        await foreach (var evt in scenario.EventBus.SubscribeAsync(parentEvents[0].RunId, afterSequence: null, ct))
        {
            if (evt.Type == AgentRunEventType.DelegationCompleted && WaitingChildRunId(evt) is null) finished.Add(evt);
            if (evt.RunId == parentEvents[0].RunId && evt.Type == AgentRunEventType.RunCompleted) break;
        }

        Assert.True(DelegationCutOff(Assert.Single(finished)));
        Assert.Contains("cut off at the agent's output limit", Assert.Single(scenario.DelegationResults));
    }

    private static bool DelegationCutOff(AgentRunEvent completed) =>
        System.Text.Json.JsonSerializer.SerializeToElement(completed.Data).GetProperty("cutOff").GetBoolean();

    [Fact]
    public async Task RunAsync_WhenModelDelegates_StoresTheDelegationLinkOnTheChildRun()
    {
        var ct = TestContext.Current.CancellationToken;
        var childAgent = AgentDefinitions.CreateDefault("Specialist", "Handles specific tasks.");
        var parentAgent = AgentDefinitions.CreateDefault(
            "Orchestrator",
            "Delegates to specialists.",
            delegationTargets: [childAgent.Id],
            chatClientName: "OpenRouter",
            modelId: "openrouter/test-model");
        var agentRegistry = new InMemoryAgentRegistry([parentAgent, childAgent]);
        var client = new Mock<IChatClient>();
        client
            .SetupSequence(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns(ToAsyncEnumerable(CreateDelegationResponse("call_1", "delegate_to_specialist", "Summarize the report.")))
            .Returns(ToAsyncEnumerable(new ChatResponse(new ChatMessage(ChatRole.Assistant, "The report says X."))))
            .Returns(ToAsyncEnumerable(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Done."))));
        var runStore = new InMemoryRunStore();
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: agentRegistry,
            chatClientProvider: new NamedOnlyChatClientProvider(client.Object, "OpenRouter"),
            runStore: runStore);

        var events = await runtime.RunAsync(new AgentRunRequest(parentAgent.Id, "Please handle this.") { TenantId = string.Empty }, ct)
            .ToListAsync(ct);

        var parentRunId = events[0].RunId;
        var started = events.First(e => e.Type == AgentRunEventType.DelegationStarted && e.RunId == parentRunId);
        var childRunId = new AgentRunId(System.Text.Json.JsonDocument
            .Parse(System.Text.Json.JsonSerializer.Serialize(started.Data)).RootElement.GetProperty("childRunId").GetGuid());
        var child = (await runStore.GetAsync(childRunId, string.Empty, ct))!;
        Assert.Equal(parentRunId, child.ParentRunId);
        Assert.Equal(parentRunId, child.RootRunId);
        Assert.Equal(1, child.DelegationDepth);
        Assert.Equal([parentAgent.Id, childAgent.Id], child.DelegationChain);
        Assert.Equal("Summarize the report.", child.Input);
        Assert.Equal("OpenRouter", child.ParentChatClientName);
        Assert.Equal("openrouter/test-model", child.ParentModelId);
        var parent = (await runStore.GetAsync(parentRunId, string.Empty, ct))!;
        Assert.Null(parent.ParentRunId);
        Assert.Equal(0, parent.DelegationDepth);
    }

    [Fact]
    public async Task RunAsync_WhenTargetHasAnOwnerModule_PassesTheTaskUnchanged()
    {
        var ct = TestContext.Current.CancellationToken;
        var parentInput = "Create a campaign for Ada with the Stanley cup. Do not publish, schedule, or generate media.";
        var childAgent = AgentDefinitions.CreateDefault("Brand & Audience Strategist", "Creates campaign briefs.") with
        {
            OwnerModule = "marketing"
        };
        var parentAgent = AgentDefinitions.CreateDefault(
            "DefaultAgent",
            "Routes work to available specialist agents.",
            delegationTargets: [childAgent.Id]);
        var registry = new InMemoryAgentRegistry([parentAgent, childAgent]);
        var client = new Mock<IChatClient>();
        client
            .SetupSequence(candidate => candidate.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns(ToAsyncEnumerable(CreateDelegationResponse(
                "call_marketing",
                "delegate_to_brand_audience_strategist",
                "create_campaign_draft")))
            .Returns(ToAsyncEnumerable(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Draft brief persisted."))))
            .Returns(ToAsyncEnumerable(new ChatResponse(new ChatMessage(ChatRole.Assistant, "The specialist persisted a draft brief."))));
        var runStore = new InMemoryRunStore();
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(client.Object),
            runStore: runStore);

        var events = await runtime.RunAsync(
                new AgentRunRequest(parentAgent.Id, parentInput) { TenantId = string.Empty },
                ct)
            .ToListAsync(ct);

        var parentRunId = events[0].RunId;
        var started = Assert.Single(events, e =>
            e.Type == AgentRunEventType.DelegationStarted && e.RunId == parentRunId);
        var delegation = System.Text.Json.JsonSerializer.SerializeToElement(started.Data);
        var childRunId = new AgentRunId(delegation.GetProperty("childRunId").GetGuid());
        var child = (await runStore.GetAsync(childRunId, string.Empty, ct))!;

        Assert.Equal("create_campaign_draft", child.Input);
    }

    [Fact]
    public async Task RunAsync_WhenChildIsStillProducing_EmitsDelegatedEventsBeforeChildCompletes()
    {
        var childAgent = AgentDefinitions.CreateDefault("Specialist", "Handles specific tasks.");
        var parentAgent = AgentDefinitions.CreateDefault(
            "Orchestrator",
            "Delegates to specialists.",
            delegationTargets: [childAgent.Id]);
        var registry = new InMemoryAgentRegistry([parentAgent, childAgent]);
        var client = new Mock<IChatClient>();
        var childGate = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var delegationMessage = new ChatMessage(ChatRole.Assistant, (string?)null);
        delegationMessage.Contents.Add(new FunctionCallContent(
            "call_1",
            "delegate_to_specialist",
            new Dictionary<string, object?> { ["task"] = "Work in progress." }));
        var parentFirstResponse = new ChatResponse(delegationMessage)
        {
            FinishReason = ChatFinishReason.ToolCalls
        };
        var childResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "Child partial output."));
        var parentSecondResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "Parent completed."));

        client
            .SetupSequence(candidate => candidate.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns(ToAsyncEnumerable(parentFirstResponse))
            .Returns(GatedAsyncEnumerable(childResponse, childGate.Task))
            .Returns(ToAsyncEnumerable(parentSecondResponse));

        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(client.Object));

        var events = new List<AgentRunEvent>();
        await using var stream = runtime.RunAsync(
            new AgentRunRequest(parentAgent.Id, "Start.") { TenantId = string.Empty },
            TestContext.Current.CancellationToken).GetAsyncEnumerator(TestContext.Current.CancellationToken);

        // The child iterator remains open after its first update. The parent
        // stream must still expose the projected child delta at this point;
        // awaiting ExecuteDelegationAsync as a List would deadlock here.
        while (await stream.MoveNextAsync())
        {
            events.Add(stream.Current);
            if (stream.Current.Type == AgentRunEventType.OutputDeltaProduced
                && stream.Current.SourceRunId is not null)
            {
                break;
            }
        }

        Assert.Contains(events, e => e.Type == AgentRunEventType.OutputDeltaProduced
            && e.SourceRunId is not null
            && e.Message.Contains("Child partial output.", StringComparison.Ordinal));

        childGate.SetResult();
        while (await stream.MoveNextAsync())
        {
            events.Add(stream.Current);
        }

        Assert.Contains(events, e => e.Type == AgentRunEventType.DelegationCompleted);
        Assert.Contains(events, e => e.Type == AgentRunEventType.RunCompleted
            && e.RunId == events[0].RunId);
    }

    [Fact]
    public async Task RunAsync_WhenDelegatedAgentCompletesWithoutOutput_ReturnsFailureResultToParent()
    {
        var ct = TestContext.Current.CancellationToken;
        var childAgent = AgentDefinitions.CreateDefault("Specialist", "Handles specific tasks.");
        var parentAgent = AgentDefinitions.CreateDefault(
            "Orchestrator",
            "Delegates to specialists.",
            delegationTargets: [childAgent.Id]);
        var registry = new InMemoryAgentRegistry([parentAgent, childAgent]);
        var parentRequests = new List<List<ChatMessage>>();
        var client = new Mock<IChatClient>();
        var turns = new Queue<IAsyncEnumerable<ChatResponseUpdate>>(
        [
            ToAsyncEnumerable(CreateDelegationResponse("call_empty", "delegate_to_specialist", "Return the result.")),
            ToAsyncEnumerable(new ChatResponse(new ChatMessage(ChatRole.Assistant, (string?)null))),
            ToAsyncEnumerable(new ChatResponse(new ChatMessage(ChatRole.Assistant, "The specialist returned no result.")))
        ]);
        client
            .Setup(candidate => candidate.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<ChatMessage> messages, ChatOptions? _, CancellationToken _) =>
            {
                parentRequests.Add(messages.ToList());
                return turns.Dequeue();
            });

        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(client.Object));

        var events = await runtime.RunAsync(
                new AgentRunRequest(parentAgent.Id, "Start.") { TenantId = string.Empty },
                ct)
            .ToListAsync(ct);

        var parentRunId = events[0].RunId;
        var delegation = Assert.Single(events, e =>
            e.Type == AgentRunEventType.DelegationCompleted && e.RunId == parentRunId);
        var delegationData = System.Text.Json.JsonSerializer.SerializeToElement(delegation.Data);

        Assert.Equal("Failed", delegationData.GetProperty("status").GetString());
        Assert.True(delegationData.GetProperty("isError").GetBoolean());
        Assert.Contains("no response or tool calls", FindFunctionResult(parentRequests[^1], "call_empty") ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(events, e => e.Type == AgentRunEventType.OutputDeltaProduced
            && e.RunId == parentRunId
            && e.Message.Contains("specialist returned no result", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task RunAsync_WhenDelegatedAgentHasNoProvider_InheritsParentProvider()
    {
        var childAgent = AgentDefinitions.CreateDefault("Specialist", "Handles specific tasks.");
        var parentAgent = AgentDefinitions.CreateDefault(
            "Orchestrator",
            "Delegates to specialists.",
            delegationTargets: [childAgent.Id],
            chatClientName: "OpenRouter",
            modelId: "openrouter/test-model");

        var agentRegistry = new InMemoryAgentRegistry([parentAgent, childAgent]);
        var mockChatClient = new Mock<IChatClient>();
        var delegationCall = new FunctionCallContent(
            "call_1",
            "delegate_to_specialist",
            new Dictionary<string, object?> { ["task"] = "Research the company." });
        var parentFirstMessage = new ChatMessage(ChatRole.Assistant, (string?)null);
        parentFirstMessage.Contents.Add(delegationCall);
        var parentFirstResponse = new ChatResponse(parentFirstMessage) { FinishReason = ChatFinishReason.ToolCalls };
        var childResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "Research completed."));
        var parentSecondResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "Specialist says: Research completed."));

        mockChatClient
            .SetupSequence(client => client.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns(ToAsyncEnumerable(parentFirstResponse))
            .Returns(ToAsyncEnumerable(childResponse))
            .Returns(ToAsyncEnumerable(parentSecondResponse));

        var provider = new NamedOnlyChatClientProvider(mockChatClient.Object, "OpenRouter");
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: agentRegistry,
            chatClientProvider: provider);

        var events = await runtime.RunAsync(
            new AgentRunRequest(parentAgent.Id, "Please handle this.")
            {
                TenantId = "tenant-a"
            },
            TestContext.Current.CancellationToken).ToListAsync(
                cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, provider.RequestedNames.Count);
        Assert.All(provider.RequestedNames, name => Assert.Equal("OpenRouter", name));
        Assert.Contains(events, e => e.Type == AgentRunEventType.OutputDeltaProduced
            && e.SourceRunId is not null
            && e.Message.Contains("Research completed.", StringComparison.Ordinal));
        Assert.DoesNotContain(events, e => e.Message.StartsWith("Echo:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_WhenDelegationIsNested_CompletesEveryAgentAndPreservesEventSources()
    {
        var grandchildAgent = AgentDefinitions.CreateDefault("Researcher", "Performs company research.");
        var childAgent = AgentDefinitions.CreateDefault(
            "Planning Assistant",
            "Coordinates research.",
            delegationTargets: [grandchildAgent.Id]);
        var parentAgent = AgentDefinitions.CreateDefault(
            "DefaultAgent",
            "Routes work.",
            delegationTargets: [childAgent.Id],
            chatClientName: "OpenRouter",
            modelId: "openrouter/test-model");

        var registry = new InMemoryAgentRegistry([parentAgent, childAgent, grandchildAgent]);
        var client = new Mock<IChatClient>();

        var parentCall = CreateDelegationResponse(
            "parent-call",
            "delegate_to_planning_assistant",
            "Research Fontaine Brasil.");
        var childCall = CreateDelegationResponse(
            "child-call",
            "delegate_to_researcher",
            "Find the company's corporate details.");

        client
            .SetupSequence(candidate => candidate.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns(ToAsyncEnumerable(parentCall))
            .Returns(ToAsyncEnumerable(childCall))
            .Returns(ToAsyncEnumerable(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Corporate data found."))))
            .Returns(ToAsyncEnumerable(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Research completed."))))
            .Returns(ToAsyncEnumerable(new ChatResponse(new ChatMessage(ChatRole.Assistant, "I found the corporate details."))));

        var nestedRunStore = new InMemoryRunStore();
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new NamedOnlyChatClientProvider(client.Object, "OpenRouter"),
            runStore: nestedRunStore);

        var events = await runtime.RunAsync(
            new AgentRunRequest(parentAgent.Id, "Research the company.")
            {
                TenantId = "tenant-a"
            },
            TestContext.Current.CancellationToken).ToListAsync(
                cancellationToken: TestContext.Current.CancellationToken);

        var rootRunId = events[0].RunId;
        Assert.Equal(2, events.Count(e => e.Type == AgentRunEventType.DelegationStarted && e.RunId == rootRunId));
        Assert.Equal(2, events.Count(e => e.Type == AgentRunEventType.DelegationCompleted && e.RunId == rootRunId));
        Assert.Equal(1, events.Count(e => e.Type == AgentRunEventType.RunCompleted && e.RunId == rootRunId));
        var streamingInvocations = client.Invocations
            .Where(invocation => invocation.Method.Name == nameof(IChatClient.GetStreamingResponseAsync))
            .ToArray();
        var childOptions = Assert.IsType<ChatOptions>(streamingInvocations[1].Arguments[1]);
        Assert.Contains(
            childOptions.Tools ?? [],
            tool => tool is AIFunction function && function.Name == "delegate_to_researcher");
        Assert.Contains(events, e => e.Type == AgentRunEventType.OutputDeltaProduced
            && e.RunId == rootRunId
            && e.SourceRunId is not null
            && e.Message.Contains("Corporate data found.", StringComparison.Ordinal));
        Assert.DoesNotContain(events, e => e.Message.StartsWith("Echo:", StringComparison.Ordinal));

        // Full-chain check: a grandchild-produced event must keep its own identity
        // distinct through *both* projection hops (grandchild -> child ->
        // root), not just "some non-null SourceRunId". Without this, a
        // three-level trace tree (section 3.4) could not tell a grandchild's
        // steps apart from its parent's own.
        // The delegation-projection loop (InMemoryAgentRuntime.ExecuteDelegationAsync)
        // both re-emits every observed child event as-is *and* republishes a
        // projected copy at the caller's level, so a nested event legitimately
        // appears more than once in the flat list returned here (e.g. the
        // grandchild's own "Corporate data found." shows up natively, once
        // projected onto the child's run, and once (or twice, once per
        // projection hop) projected onto the root run) -- Single() would be
        // fragile against that duplication; filter to the root-run-scoped
        // copies (matching the RunId == rootRunId convention already used
        // above) and use First()/Single() only where root-scoped uniqueness
        // actually holds.
        var rootDelegationStarted = events.Single(e =>
            e.Type == AgentRunEventType.DelegationStarted
            && e.RunId == rootRunId
            && e.Message.Contains("Planning Assistant"));
        Assert.Null(rootDelegationStarted.SourceRunId);

        var childDelegationStarted = events.Single(e =>
            e.Type == AgentRunEventType.DelegationStarted
            && e.RunId == rootRunId
            && e.Message.Contains("Researcher"));
        var childRunId = childDelegationStarted.SourceRunId;
        Assert.NotNull(childRunId);

        var grandchildOutput = events.First(e => e.Type == AgentRunEventType.OutputDeltaProduced
            && e.RunId == rootRunId
            && e.Message.Contains("Corporate data found.", StringComparison.Ordinal));
        Assert.NotNull(grandchildOutput.SourceRunId);
        Assert.NotEqual(rootRunId, grandchildOutput.SourceRunId);
        Assert.NotEqual(childRunId, grandchildOutput.SourceRunId);

        // The grandchild's stored record links back to the root and to its own chain.
        var storedGrandchild = (await nestedRunStore.GetAsync(grandchildOutput.SourceRunId!, "tenant-a", TestContext.Current.CancellationToken))!;
        Assert.Equal(2, storedGrandchild.DelegationDepth);
        Assert.Equal(rootRunId, storedGrandchild.RootRunId);
        Assert.Equal(childRunId, storedGrandchild.ParentRunId);
        Assert.Equal([parentAgent.Id, childAgent.Id, grandchildAgent.Id], storedGrandchild.DelegationChain);
    }

    [Fact]
    public async Task RunAsync_WhenDelegationWouldExceedMaxDepth_RejectsBeforeExecutingChild()
    {
        var childAgent = AgentDefinitions.CreateDefault("Specialist", "Handles specific tasks.");
        var parentAgent = AgentDefinitions.CreateDefault(
            "Orchestrator",
            "Delegates to specialists.",
            delegationTargets: [childAgent.Id]);

        var agentRegistry = new InMemoryAgentRegistry();
        agentRegistry.Register(parentAgent);
        agentRegistry.Register(childAgent);

        var mockChatClient = new Mock<IChatClient>();
        var delegateFunctionName = $"delegate_to_{childAgent.Name.ToLowerInvariant()}";
        var delegationCall = new FunctionCallContent(
            "call_1", delegateFunctionName, new Dictionary<string, object?> { ["task"] = "Summarize the report." });
        var parentFirstMessage = new ChatMessage(ChatRole.Assistant, (string?)null);
        parentFirstMessage.Contents.Add(delegationCall);
        var parentFirstResponse = new ChatResponse(parentFirstMessage) { FinishReason = ChatFinishReason.ToolCalls };
        var parentSecondResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "Could not delegate."));

        mockChatClient
            .SetupSequence(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns(ToAsyncEnumerable(parentFirstResponse))
            .Returns(ToAsyncEnumerable(parentSecondResponse));

        // Zero delegation depth allowed: even a first-level handoff must be rejected.
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: agentRegistry,
            chatClientProvider: new DefaultChatClientProvider(mockChatClient.Object),
            runtimeLimits: RuntimeLimits.Default with { MaxDelegationDepth = 0 });

        var request = new AgentRunRequest(parentAgent.Id, "Please handle this.") { TenantId = string.Empty };

        var events = await runtime.RunAsync(request, TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        var completedDelegation = events.Single(e => e.Type == AgentRunEventType.DelegationCompleted);
        Assert.Contains("maximum delegation depth", completedDelegation.Message);
        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.DelegationStarted);
        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.RunStarted && e.RunId != events[0].RunId);
    }

    [Fact]
    public async Task RunAsync_WhenChildAttemptsToDelegateBackToAnAncestor_RejectsAsCycle()
    {
        var agentB = AgentDefinitions.CreateDefault("AgentB", "Delegates back to A.");
        var agentA = AgentDefinitions.CreateDefault(
            "AgentA", "Delegates to B.", delegationTargets: [agentB.Id]);
        agentB = agentB with { DelegationTargets = [agentA.Id] };

        var agentRegistry = new InMemoryAgentRegistry();
        agentRegistry.Register(agentA);
        agentRegistry.Register(agentB);

        var mockChatClient = new Mock<IChatClient>();

        var aDelegatesToB = new ChatMessage(ChatRole.Assistant, (string?)null);
        aDelegatesToB.Contents.Add(new FunctionCallContent(
            "call_a", "delegate_to_agentb", new Dictionary<string, object?> { ["task"] = "Do the B part." }));
        var aFirstResponse = new ChatResponse(aDelegatesToB) { FinishReason = ChatFinishReason.ToolCalls };

        var bDelegatesToA = new ChatMessage(ChatRole.Assistant, (string?)null);
        bDelegatesToA.Contents.Add(new FunctionCallContent(
            "call_b", "delegate_to_agenta", new Dictionary<string, object?> { ["task"] = "Do the A part again." }));
        var bFirstResponse = new ChatResponse(bDelegatesToA) { FinishReason = ChatFinishReason.ToolCalls };

        var bSecondResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "B gave up on cycling back."));
        var aSecondResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "A is done."));

        mockChatClient
            .SetupSequence(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns(ToAsyncEnumerable(aFirstResponse))
            .Returns(ToAsyncEnumerable(bFirstResponse))
            .Returns(ToAsyncEnumerable(bSecondResponse))
            .Returns(ToAsyncEnumerable(aSecondResponse));

        var runtime = new InMemoryAgentRuntime(
            agentRegistry: agentRegistry,
            chatClientProvider: new DefaultChatClientProvider(mockChatClient.Object));

        var request = new AgentRunRequest(agentA.Id, "Kick off A.") { TenantId = string.Empty };

        var events = await runtime.RunAsync(request, TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Single(events, e =>
            e.Type == AgentRunEventType.DelegationCompleted
            && e.SourceRunId is null
            && e.Message.Contains("cycle"));

        // Only the initial A -> B handoff actually started; B's attempt to
        // delegate back to A was rejected before a DelegationStarted event.
        Assert.Single(events, e => e.Type == AgentRunEventType.DelegationStarted
            && e.SourceRunId is null);
        Assert.Equal(2, events.Count(e => e.Type == AgentRunEventType.DelegationCompleted
            && e.SourceRunId is null));
    }

    [Fact]
    public async Task RunAsync_WhenAgentTriesToDelegateToItself_RejectsAsCycle()
    {
        var selfDelegatingAgentId = AgentId.Create();
        var agent = AgentDefinitions.CreateDefault(
            "SelfDelegator", "Tries to delegate to itself.", delegationTargets: [selfDelegatingAgentId])
            with
        { Id = selfDelegatingAgentId };

        var agentRegistry = new InMemoryAgentRegistry();
        agentRegistry.Register(agent);

        var mockChatClient = new Mock<IChatClient>();
        var selfDelegateMessage = new ChatMessage(ChatRole.Assistant, (string?)null);
        selfDelegateMessage.Contents.Add(new FunctionCallContent(
            "call_1", "delegate_to_selfdelegator", new Dictionary<string, object?> { ["task"] = "Do it again." }));
        var firstResponse = new ChatResponse(selfDelegateMessage) { FinishReason = ChatFinishReason.ToolCalls };
        var secondResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "Gave up."));

        mockChatClient
            .SetupSequence(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns(ToAsyncEnumerable(firstResponse))
            .Returns(ToAsyncEnumerable(secondResponse));

        var runtime = new InMemoryAgentRuntime(
            agentRegistry: agentRegistry,
            chatClientProvider: new DefaultChatClientProvider(mockChatClient.Object));

        var events = await runtime.RunAsync(
            new AgentRunRequest(agent.Id, "Start.") { TenantId = string.Empty }, TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        var rejection = Assert.Single(events, e => e.Type == AgentRunEventType.DelegationCompleted);
        Assert.Contains("cycle", rejection.Message);
        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.DelegationStarted);
    }

    [Fact]
    public async Task RunAsync_WhenDelegationsExceedMaxChildAgents_RejectsSubsequentDelegationsInTheSameTurn()
    {
        var childA = AgentDefinitions.CreateDefault("ChildA", "First specialist.");
        var childB = AgentDefinitions.CreateDefault("ChildB", "Second specialist.");
        var parent = AgentDefinitions.CreateDefault(
            "Orchestrator", "Delegates to two specialists.", delegationTargets: [childA.Id, childB.Id]);

        var agentRegistry = new InMemoryAgentRegistry();
        agentRegistry.Register(parent);
        agentRegistry.Register(childA);
        agentRegistry.Register(childB);

        var mockChatClient = new Mock<IChatClient>();
        var bothDelegations = new ChatMessage(ChatRole.Assistant, (string?)null);
        bothDelegations.Contents.Add(new FunctionCallContent(
            "call_a", "delegate_to_childa", new Dictionary<string, object?> { ["task"] = "Task A." }));
        bothDelegations.Contents.Add(new FunctionCallContent(
            "call_b", "delegate_to_childb", new Dictionary<string, object?> { ["task"] = "Task B." }));
        var parentFirstResponse = new ChatResponse(bothDelegations) { FinishReason = ChatFinishReason.ToolCalls };

        var childAResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "A done."));
        var parentSecondResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "Wrapped up."));

        mockChatClient
            .SetupSequence(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns(ToAsyncEnumerable(parentFirstResponse))
            .Returns(ToAsyncEnumerable(childAResponse))
            .Returns(ToAsyncEnumerable(parentSecondResponse));

        var runtime = new InMemoryAgentRuntime(
            agentRegistry: agentRegistry,
            chatClientProvider: new DefaultChatClientProvider(mockChatClient.Object),
            runtimeLimits: RuntimeLimits.Default with { MaxChildAgents = 1 });

        var events = await runtime.RunAsync(
            new AgentRunRequest(parent.Id, "Start.") { TenantId = string.Empty }, TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Single(events, e => e.Type == AgentRunEventType.DelegationStarted);
        Assert.Single(events, e =>
            e.Type == AgentRunEventType.DelegationCompleted && e.Message.Contains("max child agents"));
    }

    [Fact]
    public async Task RunAsync_WhenDelegatedChildNeedsApproval_PausesParentAndResumesItWithChildOutput()
    {
        var ct = TestContext.Current.CancellationToken;
        var scenario = CreateApprovalDelegationScenario();

        var parentEvents = await scenario.Runtime.RunAsync(
            new AgentRunRequest(scenario.Parent.Id, "Please handle this.") { TenantId = string.Empty }, ct).ToListAsync(ct);
        var parentRunId = parentEvents[0].RunId;
        var childRunId = parentEvents
            .First(e => e.Type == AgentRunEventType.RunStarted && e.RunId != parentRunId).RunId;

        // The child is paused on its approval, and the parent pauses on the child: the delegation call has no
        // result until the child completes, so the parent's model has not been called again.
        Assert.Equal(AgentRunState.WaitingForApproval, (await scenario.RunStore.GetAsync(childRunId, string.Empty, ct))!.State);
        Assert.Equal(AgentRunState.WaitingForApproval, (await scenario.RunStore.GetAsync(parentRunId, string.Empty, ct))!.State);
        Assert.Equal(childRunId, (await scenario.RunStore.GetAsync(parentRunId, string.Empty, ct))!
            .ToolCallCheckpoint!.WaitingForDelegation!.ChildRunId);
        Assert.Contains(parentEvents, e => e.Type == AgentRunEventType.ApprovalRequested && e.RunId == childRunId);
        Assert.Empty(scenario.DelegationResults);

        // Resuming the child completes it, and its completion resumes the parent with the child's answer.
        await scenario.Runtime.ApproveToolAsync(childRunId, string.Empty, "call-secret", decidedBy: "approver-1", cancellationToken: ct);
        var resumedEvents = await scenario.Runtime.ResumeAsync(childRunId, string.Empty, ct).ToListAsync(ct);

        Assert.Equal(AgentRunState.Completed, (await scenario.RunStore.GetAsync(childRunId, string.Empty, ct))!.State);
        Assert.Equal(AgentRunState.Completed, (await scenario.RunStore.GetAsync(parentRunId, string.Empty, ct))!.State);
        Assert.Equal("Child report: 42", Assert.Single(scenario.DelegationResults));
        Assert.Contains(resumedEvents, e => e.Type == AgentRunEventType.OutputDeltaProduced
            && e.RunId == childRunId
            && e.Message.Contains("Child report: 42", StringComparison.Ordinal));
        Assert.Contains(resumedEvents, e => e.Type == AgentRunEventType.OutputDeltaProduced
            && e.RunId == parentRunId
            && e.Message.Contains("Specialist reports: Child report: 42", StringComparison.Ordinal));
        // The resumed child stays correlated to the root run's delegation tree.
        Assert.Contains(resumedEvents, e => e.RunId == childRunId && e.ParentRunId == parentRunId);
        Assert.Contains(resumedEvents, e => e.RunId == childRunId && e.RootRunId == parentRunId);
    }

    [Fact]
    public async Task ResumeAsync_WhenTheDelegatedChildToolIsApproved_TheRootStreamCarriesTheToolEventsOfTheResumedChild()
    {
        var ct = TestContext.Current.CancellationToken;
        var scenario = CreateApprovalDelegationScenario();
        var parentEvents = await scenario.Runtime.RunAsync(
            new AgentRunRequest(scenario.Parent.Id, "Please handle this.") { TenantId = string.Empty }, ct).ToListAsync(ct);
        var parentRunId = parentEvents[0].RunId;
        var childRunId = parentEvents
            .First(e => e.Type == AgentRunEventType.RunStarted && e.RunId != parentRunId).RunId;

        await scenario.Runtime.ApproveToolAsync(childRunId, string.Empty, "call-secret", decidedBy: "approver-1", cancellationToken: ct);
        await scenario.Runtime.ResumeAsync(childRunId, string.Empty, ct).ToListAsync(ct);

        // What the root's history shows is what the events API and the trace read.
        var rootEvents = new List<AgentRunEvent>();
        await foreach (var rootEvent in scenario.EventBus.SubscribeAsync(parentRunId, cancellationToken: ct))
        {
            rootEvents.Add(rootEvent);
        }

        var started = Assert.Single(rootEvents, e => e.Type == AgentRunEventType.ToolCallStarted && e.SourceRunId == childRunId);
        var completed = Assert.Single(rootEvents, e => e.Type == AgentRunEventType.ToolCallCompleted && e.SourceRunId == childRunId);
        Assert.Equal(parentRunId, started.RunId);
        Assert.Equal(parentRunId, completed.RunId);
        Assert.Contains("SecretTool", System.Text.Json.JsonSerializer.Serialize(completed.Data), StringComparison.Ordinal);
        Assert.True(started.Sequence < completed.Sequence);

        // The projection is one more delivery record on the root, never a copy of an existing one, and the root keeps one
        // strictly increasing sequence, with its own final answer after the child's events.
        Assert.Equal(rootEvents.Count, rootEvents.Select(e => e.EventId).Distinct().Count());
        Assert.Equal(rootEvents.Count, rootEvents.Select(e => e.Sequence).Distinct().Count());
        Assert.Equal(rootEvents.Select(e => e.Sequence).Order(), rootEvents.Select(e => e.Sequence));
        Assert.Single(rootEvents, e => e.Type == AgentRunEventType.RunCompleted && e.RunId == parentRunId && e.SourceRunId is null);
        Assert.True(completed.Sequence < rootEvents.Single(e => e.Type == AgentRunEventType.RunCompleted && e.SourceRunId is null).Sequence);

        // Terminal events of the child do not end the root's stream.
        Assert.DoesNotContain(rootEvents, e => e.SourceRunId == childRunId
            && e.Type is AgentRunEventType.RunCompleted or AgentRunEventType.RunFailed or AgentRunEventType.RunCancelled);
    }

    [Fact]
    public async Task ResumeAsync_WhenTheDelegatedChildToolIsApproved_TheChildOwnStreamIsNotDuplicated()
    {
        var ct = TestContext.Current.CancellationToken;
        var scenario = CreateApprovalDelegationScenario();
        var parentEvents = await scenario.Runtime.RunAsync(
            new AgentRunRequest(scenario.Parent.Id, "Please handle this.") { TenantId = string.Empty }, ct).ToListAsync(ct);
        var childRunId = parentEvents
            .First(e => e.Type == AgentRunEventType.RunStarted && e.RunId != parentEvents[0].RunId).RunId;

        await scenario.Runtime.ApproveToolAsync(childRunId, string.Empty, "call-secret", decidedBy: "approver-1", cancellationToken: ct);
        var resumed = await scenario.Runtime.ResumeAsync(childRunId, string.Empty, ct).ToListAsync(ct);

        // The stream returned to the caller of the resume is unchanged: the projection is published, not yielded again.
        Assert.Single(resumed, e => e.Type == AgentRunEventType.ToolCallStarted);
        Assert.Single(resumed, e => e.Type == AgentRunEventType.ToolCallCompleted);
        Assert.All(resumed.Where(e => e.Type == AgentRunEventType.ToolCallStarted), e => Assert.Equal(childRunId, e.RunId));
    }

    [Fact]
    public async Task RejectToolAsync_WithANoticeLocalizer_TheRootMessageIsTheHostText()
    {
        var ct = TestContext.Current.CancellationToken;
        var localizer = new RecordingLocalizer(notice => notice.Code == RuntimeNoticeCodes.DelegatedApprovalRejected
            ? $"A aprovacao de '{notice.Arguments["tool"]}' foi recusada por {notice.Arguments["decidedBy"]}: {notice.Arguments["reason"]}"
            : null);
        var scenario = CreateApprovalDelegationScenario(childAsksAgainAfterRejection: true, noticeLocalizer: localizer);

        var parentEvents = await scenario.Runtime.RunAsync(
            new AgentRunRequest(scenario.Parent.Id, "Please handle this.") { TenantId = string.Empty }, ct).ToListAsync(ct);
        var parentRunId = parentEvents[0].RunId;
        var childRunId = parentEvents
            .First(e => e.Type == AgentRunEventType.RunStarted && e.RunId != parentRunId).RunId;

        await scenario.Runtime.RejectToolAsync(childRunId, string.Empty, "call-secret", "Not now.", decidedBy: "approver-1", cancellationToken: ct);
        var resumedEvents = await scenario.Runtime.ResumeAsync(childRunId, string.Empty, ct).ToListAsync(ct);

        var rootOutput = Assert.Single(resumedEvents, e => e.RunId == parentRunId && e.Type == AgentRunEventType.OutputDeltaProduced);
        Assert.Equal("A aprovacao de 'SecretTool' foi recusada por approver-1: Not now.", rootOutput.Message);
        var notice = Assert.Single(localizer.Seen);
        Assert.Contains("was rejected (Not now)", notice.DefaultText, StringComparison.Ordinal);
        Assert.DoesNotContain("approver-1", notice.DefaultText, StringComparison.Ordinal);
        Assert.Equal("approver-1", notice.Arguments["decidedBy"]);
        Assert.Equal("Specialist", notice.Arguments["agent"]);
    }

    [Fact]
    public async Task RejectToolAsync_WhenTheNoticeLocalizerThrowsOrAnswersNothing_TheEnglishTextIsKept()
    {
        var ct = TestContext.Current.CancellationToken;
        foreach (var localizer in new IRuntimeNoticeLocalizer[]
                 {
                     new RecordingLocalizer(_ => throw new InvalidOperationException("localizer broke")),
                     new RecordingLocalizer(_ => " "),
                 })
        {
            var scenario = CreateApprovalDelegationScenario(childAsksAgainAfterRejection: true, noticeLocalizer: localizer);
            var parentEvents = await scenario.Runtime.RunAsync(
                new AgentRunRequest(scenario.Parent.Id, "Please handle this.") { TenantId = string.Empty }, ct).ToListAsync(ct);
            var parentRunId = parentEvents[0].RunId;
            var childRunId = parentEvents
                .First(e => e.Type == AgentRunEventType.RunStarted && e.RunId != parentRunId).RunId;

            await scenario.Runtime.RejectToolAsync(childRunId, string.Empty, "call-secret", "Not now.", decidedBy: "approver-1", cancellationToken: ct);
            var resumedEvents = await scenario.Runtime.ResumeAsync(childRunId, string.Empty, ct).ToListAsync(ct);

            var rootOutput = Assert.Single(resumedEvents, e => e.RunId == parentRunId && e.Type == AgentRunEventType.OutputDeltaProduced);
            Assert.Contains("The approval of 'SecretTool' was rejected (Not now)", rootOutput.Message, StringComparison.Ordinal);
        }
    }

    private sealed class RecordingLocalizer(Func<RuntimeNotice, string?> answer) : IRuntimeNoticeLocalizer
    {
        public List<RuntimeNotice> Seen { get; } = [];

        public string? Localize(RuntimeNotice notice)
        {
            Seen.Add(notice);
            return answer(notice);
        }
    }

    [Fact]
    public async Task RejectToolAsync_WhenTheDelegatedChildToolIsRejected_ChildEndsAndRootCompletesWithAClearMessage()
    {
        var ct = TestContext.Current.CancellationToken;
        // The child's model would ask for a gated tool again after any answer, like a model that keeps trying.
        var scenario = CreateApprovalDelegationScenario(childAsksAgainAfterRejection: true);

        var parentEvents = await scenario.Runtime.RunAsync(
            new AgentRunRequest(scenario.Parent.Id, "Please handle this.") { TenantId = string.Empty }, ct).ToListAsync(ct);
        var parentRunId = parentEvents[0].RunId;
        var childRunId = parentEvents
            .First(e => e.Type == AgentRunEventType.RunStarted && e.RunId != parentRunId).RunId;
        var modelCallsBeforeDecision = scenario.ModelCalls.Count;

        await scenario.Runtime.RejectToolAsync(childRunId, string.Empty, "call-secret", "Not now.", decidedBy: "approver-1", cancellationToken: ct);
        var resumedEvents = await scenario.Runtime.ResumeAsync(childRunId, string.Empty, ct).ToListAsync(ct);

        var child = (await scenario.RunStore.GetAsync(childRunId, string.Empty, ct))!;
        var root = (await scenario.RunStore.GetAsync(parentRunId, string.Empty, ct))!;
        Assert.Equal(AgentRunState.Cancelled, child.State);
        Assert.Equal(AgentRunState.Completed, root.State);
        Assert.Null(child.ToolCallCheckpoint);
        Assert.Null(root.ToolCallCheckpoint);
        // Nobody is asked again: no pending approval is left on either run, and neither model was called again.
        Assert.Equal(modelCallsBeforeDecision, scenario.ModelCalls.Count);
        Assert.DoesNotContain(resumedEvents, e => e.Type == AgentRunEventType.ApprovalRequested);

        // The root's final message tells the user which approval was rejected and why, without the reviewer's internal id.
        var rootOutput = Assert.Single(resumedEvents, e => e.RunId == parentRunId && e.Type == AgentRunEventType.OutputDeltaProduced);
        Assert.Contains("The approval of 'SecretTool' was rejected (Not now)", rootOutput.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("approver-1", rootOutput.Message, StringComparison.Ordinal);
        var rootCompleted = Assert.Single(resumedEvents, e => e.RunId == parentRunId && e.Type == AgentRunEventType.RunCompleted);
        Assert.Contains("rejected", System.Text.Json.JsonSerializer.Serialize(rootCompleted.Data), StringComparison.Ordinal);
        Assert.Contains(resumedEvents, e => e.RunId == childRunId && e.Type == AgentRunEventType.RunCancelled);
    }

    [Fact]
    public async Task RejectToolAsync_WhenTheDelegatedChildToolIsRejected_TheConversationHistoryHoldsTheDecisionAndTheResult()
    {
        var ct = TestContext.Current.CancellationToken;
        var sessionId = Guid.NewGuid().ToString();
        var scenario = CreateApprovalDelegationScenario(childAsksAgainAfterRejection: true);
        var parentEvents = await scenario.Runtime.RunAsync(
            new AgentRunRequest(scenario.Parent.Id, "Please handle this.") { TenantId = string.Empty, SessionId = sessionId }, ct).ToListAsync(ct);
        var parentRunId = parentEvents[0].RunId;
        var childRunId = parentEvents
            .First(e => e.Type == AgentRunEventType.RunStarted && e.RunId != parentRunId).RunId;

        await scenario.Runtime.RejectToolAsync(childRunId, string.Empty, "call-secret", "Not now.", decidedBy: "approver-1", cancellationToken: ct);
        var child = (await scenario.RunStore.GetAsync(childRunId, string.Empty, ct))!;
        await new Lari.AI.Runtime.Runs.Application.ApprovalDecisionNotifier(scenario.EventBus, runStore: scenario.RunStore)
            .PublishAsync(child, "call-secret", approved: false, "approver-1", "Not now.", ct);
        await scenario.Runtime.ResumeAsync(childRunId, string.Empty, ct).ToListAsync(ct);

        var rootEvents = new List<AgentRunEvent>();
        await foreach (var rootEvent in scenario.EventBus.SubscribeAsync(parentRunId, cancellationToken: ct))
        {
            rootEvents.Add(rootEvent);
        }

        // A durable event store selects a conversation's history by session id, so both events must carry the root's.
        var decided = Assert.Single(rootEvents, e => e.Type == AgentRunEventType.ApprovalDecided);
        var completed = Assert.Single(rootEvents, e => e.Type == AgentRunEventType.ToolCallCompleted && e.SourceRunId == childRunId);
        Assert.Equal(sessionId, decided.SessionId);
        Assert.Equal(sessionId, completed.SessionId);
    }

    [Fact]
    public async Task RejectToolAsync_WhenTheRootIsOnAnotherNode_TheRejectionStillCompletesTheRoot()
    {
        var ct = TestContext.Current.CancellationToken;
        var scenario = CreateApprovalDelegationScenario(childAsksAgainAfterRejection: true);
        var parentEvents = await scenario.Runtime.RunAsync(
            new AgentRunRequest(scenario.Parent.Id, "Please handle this.")
            {
                TenantId = string.Empty,
                SessionId = Guid.NewGuid().ToString()
            }, ct).ToListAsync(ct);
        var parentRunId = parentEvents[0].RunId;
        var childRunId = parentEvents
            .First(e => e.Type == AgentRunEventType.RunStarted && e.RunId != parentRunId).RunId;

        // The decision and the resume reach another instance; only the stores connect it to the first one.
        var second = scenario.CreateRuntime();
        await second.RejectToolAsync(childRunId, string.Empty, "call-secret", decidedBy: "approver-1", cancellationToken: ct);
        await second.ResumeAsync(childRunId, string.Empty, ct).ToListAsync(ct);

        Assert.Equal(AgentRunState.Cancelled, (await scenario.RunStore.GetAsync(childRunId, string.Empty, ct))!.State);
        Assert.Equal(AgentRunState.Completed, (await scenario.RunStore.GetAsync(parentRunId, string.Empty, ct))!.State);
    }

    [Fact]
    public async Task DelegatedApprovalDecision_TakenOnTheRootRunId_ReachesTheChildThatWaits()
    {
        var ct = TestContext.Current.CancellationToken;
        var scenario = CreateApprovalDelegationScenario(childAsksAgainAfterRejection: true);
        var parentEvents = await scenario.Runtime.RunAsync(
            new AgentRunRequest(scenario.Parent.Id, "Please handle this.") { TenantId = string.Empty }, ct).ToListAsync(ct);
        var parentRunId = parentEvents[0].RunId;
        var childRunId = parentEvents
            .First(e => e.Type == AgentRunEventType.RunStarted && e.RunId != parentRunId).RunId;

        // The approval waits on the child, and a person who only knows the root run asks about it by the root's id.
        var target = await DelegatedApproval.ResolveAsync(scenario.RunStore, parentRunId, string.Empty, "call-secret", ct);
        Assert.Equal(childRunId, target);

        // Anything that is not waiting on that call keeps the run it was asked about.
        Assert.Equal(parentRunId, await DelegatedApproval.ResolveAsync(scenario.RunStore, parentRunId, string.Empty, "unknown-call", ct));
        Assert.Equal(childRunId, await DelegatedApproval.ResolveAsync(scenario.RunStore, childRunId, string.Empty, "call-secret", ct));
    }

    [Fact]
    public async Task ResumeAsync_WhenTheApprovedChildFails_ParentReceivesAnErrorResultAndCompletes()
    {
        var ct = TestContext.Current.CancellationToken;
        var scenario = CreateApprovalDelegationScenario(childFailsAfterApproval: true);

        var parentEvents = await scenario.Runtime.RunAsync(
            new AgentRunRequest(scenario.Parent.Id, "Please handle this.") { TenantId = string.Empty }, ct).ToListAsync(ct);
        var parentRunId = parentEvents[0].RunId;
        var childRunId = parentEvents
            .First(e => e.Type == AgentRunEventType.RunStarted && e.RunId != parentRunId).RunId;

        await scenario.Runtime.ApproveToolAsync(childRunId, string.Empty, "call-secret", decidedBy: "approver-1", cancellationToken: ct);
        await scenario.Runtime.ResumeAsync(childRunId, string.Empty, ct).ToListAsync(ct);

        Assert.Equal(AgentRunState.Failed, (await scenario.RunStore.GetAsync(childRunId, string.Empty, ct))!.State);
        Assert.Equal(AgentRunState.Completed, (await scenario.RunStore.GetAsync(parentRunId, string.Empty, ct))!.State);
        Assert.Contains("Delegation ended with status Failed", Assert.Single(scenario.DelegationResults), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ResumeAsync_WhenTheParentContinuationFails_ParentEndsFailed()
    {
        var ct = TestContext.Current.CancellationToken;
        var scenario = CreateApprovalDelegationScenario(parentFailsAfterDelegation: true);

        var parentEvents = await scenario.Runtime.RunAsync(
            new AgentRunRequest(scenario.Parent.Id, "Please handle this.") { TenantId = string.Empty }, ct).ToListAsync(ct);
        var parentRunId = parentEvents[0].RunId;
        var childRunId = parentEvents
            .First(e => e.Type == AgentRunEventType.RunStarted && e.RunId != parentRunId).RunId;

        await scenario.Runtime.ApproveToolAsync(childRunId, string.Empty, "call-secret", decidedBy: "approver-1", cancellationToken: ct);
        var resumedEvents = await scenario.Runtime.ResumeAsync(childRunId, string.Empty, ct).ToListAsync(ct);

        Assert.Equal(AgentRunState.Completed, (await scenario.RunStore.GetAsync(childRunId, string.Empty, ct))!.State);
        Assert.Equal(AgentRunState.Failed, (await scenario.RunStore.GetAsync(parentRunId, string.Empty, ct))!.State);
        Assert.Single(resumedEvents, e => e.RunId == parentRunId && e.Type == AgentRunEventType.RunFailed);
    }

    [Fact]
    public async Task CancelWaitingRunAsync_WhenDelegatedChildIsCancelledWhileWaiting_EndsChildAndLeavesParentUnaffected()
    {
        var ct = TestContext.Current.CancellationToken;
        var scenario = CreateApprovalDelegationScenario();

        var parentEvents = await scenario.Runtime.RunAsync(
            new AgentRunRequest(scenario.Parent.Id, "Please handle this.") { TenantId = string.Empty }, ct).ToListAsync(ct);
        var parentRunId = parentEvents[0].RunId;
        var childRunId = parentEvents
            .First(e => e.Type == AgentRunEventType.RunStarted && e.RunId != parentRunId).RunId;

        await scenario.Runtime.CancelWaitingRunAsync(childRunId, string.Empty, ct);

        Assert.Equal(AgentRunState.Cancelled, (await scenario.RunStore.GetAsync(childRunId, string.Empty, ct))!.State);
        Assert.Equal(AgentRunState.Completed, (await scenario.RunStore.GetAsync(parentRunId, string.Empty, ct))!.State);
        // The parent resumes with the cancellation as the outcome of its delegation call.
        Assert.Contains("Cancelled", Assert.Single(scenario.DelegationResults), StringComparison.Ordinal);
        Assert.Null((await scenario.RunStore.GetAsync(childRunId, string.Empty, ct))!.ToolCallCheckpoint);
    }

    [Fact]
    public async Task RunAsync_WhenDelegatedChildFinishesBeforeParentRecordsItsPause_ParentContinuesWithTheChildResult()
    {
        var ct = TestContext.Current.CancellationToken;
        var scenario = CreateApprovalDelegationScenario();

        // The child is approved and resumed from the consumer of the parent's stream. That happens after the child
        // has paused and before the parent has recorded its own pause, so the parent must continue without waiting.
        var parentEvents = new List<AgentRunEvent>();
        AgentRunId? parentRunId = null;
        await foreach (var evt in scenario.Runtime.RunAsync(
            new AgentRunRequest(scenario.Parent.Id, "Please handle this.") { TenantId = string.Empty }, ct))
        {
            parentEvents.Add(evt);
            parentRunId ??= evt.RunId;
            if (WaitingChildRunId(evt) is { } childRunId)
            {
                await scenario.Runtime.ApproveToolAsync(childRunId, string.Empty, "call-secret", decidedBy: "approver-1", cancellationToken: ct);
                await scenario.Runtime.ResumeAsync(childRunId, string.Empty, ct).ToListAsync(ct);
            }
        }

        Assert.Equal(AgentRunState.Completed, (await scenario.RunStore.GetAsync(parentRunId!, string.Empty, ct))!.State);
        Assert.Equal("Child report: 42", Assert.Single(scenario.DelegationResults));
        Assert.Contains(parentEvents, e => e.RunId == parentRunId && e.Type == AgentRunEventType.RunCompleted);
    }

    [Fact]
    public async Task RunAsync_WhenDelegatedChildFinishesBeforeParentRecordsItsPause_OnTwoRuntimeInstances_ParentContinuesExactlyOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        var scenario = CreateApprovalDelegationScenario();
        var second = scenario.CreateRuntime();

        // The child is approved and finished on a second instance while the first, which runs the parent, has not
        // recorded the parent's pause yet. Only the stores connect the two, so the parent must pick the result up
        // from them and continue exactly once.
        var parentEvents = new List<AgentRunEvent>();
        AgentRunId? parentRunId = null;
        await foreach (var evt in scenario.Runtime.RunAsync(
            new AgentRunRequest(scenario.Parent.Id, "Please handle this.") { TenantId = string.Empty }, ct))
        {
            parentEvents.Add(evt);
            parentRunId ??= evt.RunId;
            if (WaitingChildRunId(evt) is { } childRunId)
            {
                await second.ApproveToolAsync(childRunId, string.Empty, "call-secret", decidedBy: "approver-1", cancellationToken: ct);
                await second.ResumeAsync(childRunId, string.Empty, ct).ToListAsync(ct);
            }
        }

        Assert.Equal(AgentRunState.Completed, (await scenario.RunStore.GetAsync(parentRunId!, string.Empty, ct))!.State);
        Assert.Equal("Child report: 42", Assert.Single(scenario.DelegationResults));
        Assert.Single(parentEvents, e => e.RunId == parentRunId && e.Type == AgentRunEventType.RunCompleted);
    }

    [Fact]
    public async Task ResumeAsync_OnANewRuntimeInstance_ChildResultResumesTheParent()
    {
        var ct = TestContext.Current.CancellationToken;
        var scenario = CreateApprovalDelegationScenario();

        // The parent has a session, so its paused round is durable; the first instance then goes away.
        var parentEvents = await scenario.Runtime.RunAsync(
            new AgentRunRequest(scenario.Parent.Id, "Please handle this.")
            {
                TenantId = string.Empty,
                SessionId = Guid.NewGuid().ToString()
            }, ct).ToListAsync(ct);
        var parentRunId = parentEvents[0].RunId;
        var childRunId = parentEvents
            .First(e => e.Type == AgentRunEventType.RunStarted && e.RunId != parentRunId).RunId;
        Assert.Equal(AgentRunState.WaitingForApproval, (await scenario.RunStore.GetAsync(parentRunId, string.Empty, ct))!.State);

        // A delegated child never has a session, so its paused transcript lives in its stored checkpoint and a second
        // node resumes it from there, then hands the result to the parent through the stored link.
        var second = scenario.CreateRuntime();
        Assert.False(string.IsNullOrEmpty((await scenario.RunStore.GetAsync(childRunId, string.Empty, ct))!.ToolCallCheckpoint?.TranscriptJson));
        await second.ApproveToolAsync(childRunId, string.Empty, "call-secret", decidedBy: "approver-1", cancellationToken: ct);
        var resumed = await second.ResumeAsync(childRunId, string.Empty, ct).ToListAsync(ct);

        Assert.Equal(AgentRunState.Completed, (await scenario.RunStore.GetAsync(childRunId, string.Empty, ct))!.State);
        Assert.Equal(AgentRunState.Completed, (await scenario.RunStore.GetAsync(parentRunId, string.Empty, ct))!.State);
        Assert.Equal("Child report: 42", Assert.Single(scenario.DelegationResults));
        Assert.Contains(resumed, e => e.RunId == childRunId && e.ParentRunId == parentRunId && e.RootRunId == parentRunId);
        Assert.Null((await scenario.RunStore.GetAsync(childRunId, string.Empty, ct))!.ToolCallCheckpoint);
        Assert.Null((await scenario.RunStore.GetAsync(parentRunId, string.Empty, ct))!.ToolCallCheckpoint);
    }

    [Fact]
    public async Task ResumeAsync_WhenADispatcherIsRegistered_ParentIsDispatchedNotRunInline()
    {
        var ct = TestContext.Current.CancellationToken;
        var dispatcher = new RecordingContinuationDispatcher();
        var scenario = CreateApprovalDelegationScenario(continuationDispatcher: dispatcher);

        var parentEvents = await scenario.Runtime.RunAsync(
            new AgentRunRequest(scenario.Parent.Id, "Please handle this.")
            {
                TenantId = string.Empty,
                SessionId = Guid.NewGuid().ToString()
            }, ct).ToListAsync(ct);
        var parentRunId = parentEvents[0].RunId;
        var childRunId = parentEvents
            .First(e => e.Type == AgentRunEventType.RunStarted && e.RunId != parentRunId).RunId;

        await scenario.Runtime.ApproveToolAsync(childRunId, string.Empty, "call-secret", decidedBy: "approver-1", cancellationToken: ct);
        var childEvents = await scenario.Runtime.ResumeAsync(childRunId, string.Empty, ct).ToListAsync(ct);

        // The child's stream carries only the child; the parent is handed to the dispatcher with the result stored.
        Assert.Equal(parentRunId, Assert.Single(dispatcher.Dispatched));
        Assert.DoesNotContain(childEvents, e => e.RunId == parentRunId);
        var waiting = (await scenario.RunStore.GetAsync(parentRunId, string.Empty, ct))!;
        Assert.Equal(AgentRunState.WaitingForApproval, waiting.State);
        Assert.Null(waiting.ToolCallCheckpoint!.WaitingForDelegation);
        Assert.Single(waiting.ToolCallCheckpoint.CompletedCalls);
        Assert.Empty(scenario.DelegationResults);

        // The dispatched continuation is an ordinary resume of the parent.
        await scenario.Runtime.ResumeAsync(parentRunId, string.Empty, ct).ToListAsync(ct);

        Assert.Equal(AgentRunState.Completed, (await scenario.RunStore.GetAsync(parentRunId, string.Empty, ct))!.State);
        Assert.Equal("Child report: 42", Assert.Single(scenario.DelegationResults));
    }

    [Fact]
    public async Task ADelegatedParentResumedThroughTheOrchestrator_CompletesUnderItsOwnDispatch()
    {
        var ct = TestContext.Current.CancellationToken;
        ApprovalDelegationScenario? scenario = null;
        var services = new ServiceCollection();
        services.AddSingleton<IAgentRunOrchestrator>(_ => new SingleNodeAgentRunOrchestrator(scenario!.Runtime, scenario.RunStore));
        var dispatcher = new OrchestratorRunContinuationDispatcher(
            services.BuildServiceProvider());
        scenario = CreateApprovalDelegationScenario(continuationDispatcher: dispatcher);
        var orchestrator = new SingleNodeAgentRunOrchestrator(scenario.Runtime, scenario.RunStore);

        var parentEvents = await scenario.Runtime.RunAsync(
            new AgentRunRequest(scenario.Parent.Id, "Please handle this.")
            {
                TenantId = string.Empty,
                SessionId = Guid.NewGuid().ToString()
            }, ct).ToListAsync(ct);
        var parentRunId = parentEvents[0].RunId;
        var childRunId = parentEvents
            .First(e => e.Type == AgentRunEventType.RunStarted && e.RunId != parentRunId).RunId;

        await scenario.Runtime.ApproveToolAsync(childRunId, string.Empty, "call-secret", decidedBy: "approver-1", cancellationToken: ct);
        var childEvents = await orchestrator.ProcessRunAsync(childRunId, string.Empty, ct).ToListAsync(ct);

        // The parent is not run inside the child's processing; it completes as its own dispatch.
        Assert.DoesNotContain(childEvents, e => e.RunId == parentRunId);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(60);
        while (DateTimeOffset.UtcNow < deadline
            && (await scenario.RunStore.GetAsync(parentRunId, string.Empty, ct))!.State != AgentRunState.Completed)
        {
            await Task.Delay(20, ct);
        }

        Assert.Equal(AgentRunState.Completed, (await scenario.RunStore.GetAsync(parentRunId, string.Empty, ct))!.State);
        Assert.Equal("Child report: 42", Assert.Single(scenario.DelegationResults));
    }

    [Fact]
    public async Task ADelegatedParentDispatchedThroughTheDistributedOrchestrator_SurvivesAShortStaleWindowSweep()
    {
        var ct = TestContext.Current.CancellationToken;
        // The liveness window is measured on a clock the test moves itself, not on wall time: a loaded machine can delay
        // a heartbeat by more than the 200 ms window, which made the sweep take a healthy parent for an abandoned one.
        var clock = new SteppedTimeProvider(DateTimeOffset.UtcNow);
        var gate = new ParentGate();
        var lockService = new Lari.AI.Runtime.Shared.Concurrency.NoOpDistributedLockService();
        ApprovalDelegationScenario? scenario = null;
        var services = new ServiceCollection();
        services.AddSingleton<IAgentRunOrchestrator>(_ => new DistributedAgentRunOrchestrator(
            scenario!.Runtime,
            scenario.RunStore,
            lockService,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<DistributedAgentRunOrchestrator>.Instance,
            renewalInterval: TimeSpan.FromMilliseconds(20),
            timeProvider: clock));
        var dispatcher = new OrchestratorRunContinuationDispatcher(services.BuildServiceProvider());
        scenario = CreateApprovalDelegationScenario(
            continuationDispatcher: dispatcher,
            parentGate: gate);
        var orchestrator = new DistributedAgentRunOrchestrator(
            scenario.Runtime,
            scenario.RunStore,
            lockService,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<DistributedAgentRunOrchestrator>.Instance,
            renewalInterval: TimeSpan.FromMilliseconds(20),
            timeProvider: clock);

        var parentEvents = await scenario.Runtime.RunAsync(
            new AgentRunRequest(scenario.Parent.Id, "Please handle this.")
            {
                TenantId = string.Empty,
                SessionId = Guid.NewGuid().ToString()
            }, ct).ToListAsync(ct);
        var parentRunId = parentEvents[0].RunId;
        var childRunId = parentEvents
            .First(e => e.Type == AgentRunEventType.RunStarted && e.RunId != parentRunId).RunId;

        // A sweep with a short stale window runs while the parent works. The parent has its own heartbeat, so it
        // is not taken for abandoned.
        var sweeper = new Lari.AI.Runtime.Runs.Application.AbandonedRunRecoveryService(
            scenario.RunStore,
            lockService,
            scenario.EventBus,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Lari.AI.Runtime.Runs.Application.AbandonedRunRecoveryService>.Instance,
            pollInterval: TimeSpan.FromMilliseconds(50),
            staleAfter: TimeSpan.FromMilliseconds(200),
            timeProvider: clock);
        await sweeper.StartAsync(ct);
        try
        {
            await scenario.Runtime.ApproveToolAsync(childRunId, string.Empty, "call-secret", decidedBy: "approver-1", cancellationToken: ct);
            await orchestrator.ProcessRunAsync(childRunId, string.Empty, ct).ToListAsync(ct);

            // The parent runs under its own orchestrator and is held inside its model call.
            await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(60), ct);

            // Five stale windows pass on the test clock, in steps smaller than one window. Each step first waits until the
            // parent's own heartbeat carries the current reading, so only a parent that really renews can pass every sweep.
            for (var step = 0; step < 10; step++)
            {
                await WaitForHeartbeatAsync(scenario.RunStore, parentRunId, clock.GetUtcNow(), ct);
                clock.Advance(TimeSpan.FromMilliseconds(100));
                await sweeper.RecoverAbandonedRunsAsync(ct);
                Assert.Equal(AgentRunState.Running, (await scenario.RunStore.GetAsync(parentRunId, string.Empty, ct))!.State);
            }

            gate.Release.TrySetResult();
            var deadline = DateTimeOffset.UtcNow.AddSeconds(60);
            while (DateTimeOffset.UtcNow < deadline
                && !AgentRunTransitions.IsTerminal((await scenario.RunStore.GetAsync(parentRunId, string.Empty, ct))!.State))
            {
                await Task.Delay(20, ct);
            }
        }
        finally
        {
            gate.Release.TrySetResult();
            await sweeper.StopAsync(CancellationToken.None);
        }

        Assert.Equal(AgentRunState.Completed, (await scenario.RunStore.GetAsync(parentRunId, string.Empty, ct))!.State);
        Assert.Equal("Child report: 42", Assert.Single(scenario.DelegationResults));
    }

    private sealed class RecordingContinuationDispatcher : IRunContinuationDispatcher
    {
        public List<AgentRunId> Dispatched { get; } = [];

        public ValueTask DispatchAsync(AgentRunId runId, string tenantId, CancellationToken cancellationToken = default)
        {
            Dispatched.Add(runId);
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task RunAsync_WhenTheChildModelThrows_ParentSeesAnErrorResultAndCompletes()
    {
        var ct = TestContext.Current.CancellationToken;
        var childAgent = AgentDefinitions.CreateDefault("Specialist", "Handles specific tasks.");
        var parentAgent = AgentDefinitions.CreateDefault("Orchestrator", "Delegates.", delegationTargets: [childAgent.Id]);
        var agentRegistry = new InMemoryAgentRegistry();
        agentRegistry.Register(parentAgent);
        agentRegistry.Register(childAgent);
        var parentRequests = new List<List<ChatMessage>>();
        var client = new Mock<IChatClient>();
        var turns = new Queue<IAsyncEnumerable<ChatResponseUpdate>>(
        [
            ToAsyncEnumerable(CreateDelegationResponse("call_1", "delegate_to_specialist", "Summarize.")),
            FailingStream("child model failed"),
            ToAsyncEnumerable(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Parent carries on.")))
        ]);
        client
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<ChatMessage> messages, ChatOptions? _, CancellationToken _) =>
            {
                parentRequests.Add(messages.ToList());
                return turns.Dequeue();
            });
        var runStore = new InMemoryRunStore();
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: agentRegistry,
            chatClientProvider: new DefaultChatClientProvider(client.Object),
            runStore: runStore);

        var events = await runtime.RunAsync(new AgentRunRequest(parentAgent.Id, "go") { TenantId = string.Empty }, ct)
            .ToListAsync(ct);

        var parentId = events[0].RunId;
        var childId = events.Single(e => e.Type == AgentRunEventType.RunStarted && e.RunId != parentId).RunId;
        Assert.Equal(AgentRunState.Failed, (await runStore.GetAsync(childId, string.Empty, ct))!.State);
        Assert.Equal(AgentRunState.Completed, (await runStore.GetAsync(parentId, string.Empty, ct))!.State);
        Assert.NotNull(FindFunctionResult(parentRequests[^1], "call_1"));
    }

    [Fact]
    public async Task RunAsync_WhenForwardingAChildEventFails_ParentSeesAnErrorResultAndCompletes()
        => await ForwardingFailureAsync(new InvalidOperationException("event bus failed"), expectedLevel: LogLevel.Error);

    [Fact]
    public async Task RunAsync_WhenTheChildFailsWithAProviderRefusal_TheParentLineIsAWarningWithoutAStack()
        => await ForwardingFailureAsync(new LariException(LariErrorCategory.RateLimited, "slow down"), expectedLevel: LogLevel.Warning);

    private static async Task ForwardingFailureAsync(Exception failure, LogLevel expectedLevel)
    {
        var ct = TestContext.Current.CancellationToken;
        var childAgent = AgentDefinitions.CreateDefault("Specialist", "Handles specific tasks.");
        var parentAgent = AgentDefinitions.CreateDefault("Orchestrator", "Delegates.", delegationTargets: [childAgent.Id]);
        var agentRegistry = new InMemoryAgentRegistry();
        agentRegistry.Register(parentAgent);
        agentRegistry.Register(childAgent);
        var parentRequests = new List<List<ChatMessage>>();
        var client = new Mock<IChatClient>();
        var turns = new Queue<IAsyncEnumerable<ChatResponseUpdate>>(
        [
            ToAsyncEnumerable(CreateDelegationResponse("call_1", "delegate_to_specialist", "Summarize.")),
            ToAsyncEnumerable(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Child answer."))),
            ToAsyncEnumerable(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Parent carries on.")))
        ]);
        client
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<ChatMessage> messages, ChatOptions? _, CancellationToken _) =>
            {
                parentRequests.Add(messages.ToList());
                return turns.Dequeue();
            });
        var runStore = new InMemoryRunStore();
        var logger = new RecordingLogger();
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: agentRegistry,
            chatClientProvider: new DefaultChatClientProvider(client.Object),
            runStore: runStore,
            runEventBus: new ThrowOnceOnProjectedEventBus(failure),
            logger: logger);

        var events = await runtime.RunAsync(new AgentRunRequest(parentAgent.Id, "go") { TenantId = string.Empty }, ct)
            .ToListAsync(ct);

        // The line that ties the child to its parent is always written, at the level of the kind of failure.
        var line = Assert.Single(logger.Entries, e => e.Text.Contains("Delegated child", StringComparison.Ordinal) && e.Level >= LogLevel.Warning);
        Assert.Equal(expectedLevel, line.Level);
        Assert.Equal(expectedLevel == LogLevel.Error, line.Exception is not null);

        var parentId = events[0].RunId;
        var childId = events.Single(e => e.Type == AgentRunEventType.RunStarted && e.RunId != parentId).RunId;
        Assert.Equal(AgentRunState.Failed, (await runStore.GetAsync(childId, string.Empty, ct))!.State);
        Assert.Equal(AgentRunState.Completed, (await runStore.GetAsync(parentId, string.Empty, ct))!.State);
        Assert.NotNull(FindFunctionResult(parentRequests[^1], "call_1"));
    }

    private sealed class RecordingLogger : ILogger<InMemoryAgentRuntime>
    {
        public List<(LogLevel Level, string Text, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries)
            {
                Entries.Add((logLevel, formatter(state, exception), exception));
            }
        }
    }

    /// <summary>Fails the first publish of an event that a child run projected into its parent's stream.</summary>
    private sealed class ThrowOnceOnProjectedEventBus(Exception failure) : Lari.AI.Core.Runs.Ports.IRunEventBus
    {
        private readonly InMemoryRunEventBus _inner = new();
        private int _thrown;

        public async ValueTask PublishAsync(AgentRunEvent runEvent, CancellationToken cancellationToken = default)
        {
            if (runEvent.SourceRunId is not null && Interlocked.Exchange(ref _thrown, 1) == 0)
            {
                throw failure;
            }

            await _inner.PublishAsync(runEvent, cancellationToken);
        }

        public IAsyncEnumerable<AgentRunEvent> SubscribeAsync(AgentRunId runId, long? afterSequence = null, CancellationToken cancellationToken = default)
            => _inner.SubscribeAsync(runId, afterSequence, cancellationToken);

        public ValueTask<long> GetLastSequenceAsync(AgentRunId runId, CancellationToken cancellationToken = default)
            => _inner.GetLastSequenceAsync(runId, cancellationToken);
    }

    [Fact]
    public async Task ResumeAsync_WhenRunWaitsForDelegatedChild_RefusesAndLeavesTheRunWaiting()
    {
        var ct = TestContext.Current.CancellationToken;
        var scenario = CreateApprovalDelegationScenario();

        var parentEvents = await scenario.Runtime.RunAsync(
            new AgentRunRequest(scenario.Parent.Id, "Please handle this.") { TenantId = string.Empty }, ct).ToListAsync(ct);
        var parentRunId = parentEvents[0].RunId;

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await scenario.Runtime.ResumeAsync(parentRunId, string.Empty, ct).ToListAsync(ct));
        Assert.Contains("delegated child run", exception.Message, StringComparison.Ordinal);
        Assert.Equal(AgentRunState.WaitingForApproval, (await scenario.RunStore.GetAsync(parentRunId, string.Empty, ct))!.State);
    }

    /// <summary>The child run a parent is paused on, when the event reports a delegation that is waiting for approval.</summary>
    private static AgentRunId? WaitingChildRunId(AgentRunEvent evt)
    {
        if (evt.Type != AgentRunEventType.DelegationCompleted)
        {
            return null;
        }

        var data = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(evt.Data)).RootElement;
        if (data.ValueKind != System.Text.Json.JsonValueKind.Object
            || !data.TryGetProperty("status", out var status)
            || status.GetString() != nameof(AgentRunState.WaitingForApproval))
        {
            return null;
        }

        return new AgentRunId(data.GetProperty("childRunId").GetGuid());
    }

    /// <summary>
    /// A parent that delegates to a specialist whose only tool requires approval. The scripted
    /// model answers the delegation with the child's output, and records what the parent saw as
    /// the result of its delegation call.
    /// </summary>
    [Fact]
    public async Task ResumeAsync_OfADelegatedChild_ReadsTheRootSequenceOnceForAllItsProjectedEvents()
    {
        var ct = TestContext.Current.CancellationToken;
        var bus = new SequenceReadCountingBus();
        var scenario = CreateApprovalDelegationScenario(continuationDispatcher: Mock.Of<IRunContinuationDispatcher>(), eventBus: bus);
        var parentEvents = await scenario.Runtime.RunAsync(
            new AgentRunRequest(scenario.Parent.Id, "Please handle this.") { TenantId = string.Empty }, ct).ToListAsync(ct);
        var parentRunId = parentEvents[0].RunId;
        var childRunId = parentEvents
            .First(e => e.Type == AgentRunEventType.RunStarted && e.RunId != parentRunId).RunId;
        await scenario.Runtime.ApproveToolAsync(childRunId, string.Empty, "call-secret", decidedBy: "approver-1", cancellationToken: ct);
        var readsBefore = bus.SequenceReads(parentRunId);
        var projectedBefore = bus.Projected;

        await scenario.Runtime.ResumeAsync(childRunId, string.Empty, ct).ToListAsync(ct);

        Assert.True(bus.Projected - projectedBefore >= 2);
        // One for the copied events and one for the hand-over of the result to the root, whatever the number of events.
        Assert.Equal(2, bus.SequenceReads(parentRunId) - readsBefore);
    }

    private sealed class SequenceReadCountingBus : Lari.AI.Core.Runs.Ports.IRunEventBus
    {
        private readonly InMemoryRunEventBus _inner = new();
        private readonly System.Collections.Concurrent.ConcurrentDictionary<AgentRunId, int> _reads = new();

        public int Projected { get; private set; }

        public int SequenceReads(AgentRunId runId) => _reads.GetValueOrDefault(runId);

        public ValueTask PublishAsync(AgentRunEvent runEvent, CancellationToken cancellationToken = default)
        {
            if (runEvent.SourceRunId is not null)
            {
                Projected++;
            }

            return _inner.PublishAsync(runEvent, cancellationToken);
        }

        public IAsyncEnumerable<AgentRunEvent> SubscribeAsync(AgentRunId runId, long? afterSequence = null, CancellationToken cancellationToken = default)
            => _inner.SubscribeAsync(runId, afterSequence, cancellationToken);

        public ValueTask<long> GetLastSequenceAsync(AgentRunId runId, CancellationToken cancellationToken = default)
        {
            _reads.AddOrUpdate(runId, 1, static (_, count) => count + 1);
            return _inner.GetLastSequenceAsync(runId, cancellationToken);
        }
    }

    [Fact]
    public async Task RunAsync_TheDelegationFunctionTellsTheModelToBoundTheAnswerLength()
    {
        var ct = TestContext.Current.CancellationToken;
        var target = AgentDefinitions.CreateDefault("Specialist", "Handles work.", "You are a specialist.");
        var parent = AgentDefinitions.CreateDefault("Orchestrator", "Delegates.", "You orchestrate.", delegationTargets: [target.Id]);
        var descriptions = new List<string>();
        var client = new Mock<IChatClient>();
        client
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<ChatMessage> _, ChatOptions? options, CancellationToken _) =>
            {
                descriptions.AddRange(options?.Tools?.Where(tool => tool.Name.StartsWith("delegate_to_", StringComparison.Ordinal))
                    .Select(tool => tool.Description) ?? []);
                return ToAsyncEnumerable(new ChatResponse(new ChatMessage(ChatRole.Assistant, "done")));
            });
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: new InMemoryAgentRegistry([parent, target]),
            chatClientProvider: new DefaultChatClientProvider(client.Object));

        await runtime.RunAsync(new AgentRunRequest(parent.Id, "hello") { TenantId = string.Empty }, ct).ToListAsync(ct);

        Assert.Contains("how long", Assert.Single(descriptions), StringComparison.Ordinal);
    }

    private static ApprovalDelegationScenario CreateApprovalDelegationScenario(
        bool childFailsAfterApproval = false,
        bool parentFailsAfterDelegation = false,
        IRunContinuationDispatcher? continuationDispatcher = null,
        ParentGate? parentGate = null,
        bool childAsksAgainAfterRejection = false,
        IRuntimeNoticeLocalizer? noticeLocalizer = null,
        bool childAnswerCutOff = false,
        Lari.AI.Core.Runs.Ports.IRunEventBus? eventBus = null)
    {
        var child = AgentDefinitions.CreateDefault("Specialist", "Handles gated work.", "You are a specialist.") with
        {
            Tools = [new ToolDescriptor("SecretTool", "Reads a secret.", []) { RequiresApproval = true }]
        };
        var parent = AgentDefinitions.CreateDefault(
            "Orchestrator",
            "Delegates to specialists.",
            "You orchestrate specialists.",
            delegationTargets: [child.Id]);

        var delegationResults = new List<string>();
        var modelCalls = new List<string>();
        var client = new Mock<IChatClient>();
        client
            .Setup(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<ChatMessage> messages, ChatOptions? options, CancellationToken _) =>
            {
                var history = messages.ToList();
                modelCalls.Add(options?.Tools?.Select(tool => tool.Name).Contains("delegate_to_specialist") == true ? "parent" : "child");
                var offered = options?.Tools?.Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal) ?? [];

                var delegationResult = FindFunctionResult(history, "call-delegate");
                if (delegationResult is not null)
                {
                    delegationResults.Add(delegationResult);
                    if (parentFailsAfterDelegation)
                    {
                        return FailingStream("parent model failed");
                    }

                    if (parentGate is not null)
                    {
                        return GatedStream(
                            ToAsyncEnumerable(new ChatResponse(
                                new ChatMessage(ChatRole.Assistant, $"Specialist reports: {delegationResult}"))),
                            parentGate);
                    }

                    return ToAsyncEnumerable(new ChatResponse(
                        new ChatMessage(ChatRole.Assistant, $"Specialist reports: {delegationResult}")));
                }

                if (offered.Contains("delegate_to_specialist"))
                {
                    return ToAsyncEnumerable(CreateDelegationResponse("call-delegate", "delegate_to_specialist", "Check the secret."));
                }

                if (childAsksAgainAfterRejection && FindFunctionResult(history, "call-secret") is { } secretResult
                    && secretResult.Contains("rejected", StringComparison.OrdinalIgnoreCase))
                {
                    var again = new ChatMessage(ChatRole.Assistant, (string?)null);
                    again.Contents.Add(new FunctionCallContent("call-secret-2", "SecretTool"));
                    return ToAsyncEnumerable(new ChatResponse(again) { FinishReason = ChatFinishReason.ToolCalls });
                }

                if (FindFunctionResult(history, "call-secret") is not null)
                {
                    if (childFailsAfterApproval)
                    {
                        return FailingStream("child model failed");
                    }

                    return ToAsyncEnumerable(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Child report: 42"))
                    {
                        FinishReason = childAnswerCutOff ? ChatFinishReason.Length : ChatFinishReason.Stop
                    });
                }

                var secretCall = new ChatMessage(ChatRole.Assistant, (string?)null);
                secretCall.Contents.Add(new FunctionCallContent("call-secret", "SecretTool"));
                return ToAsyncEnumerable(new ChatResponse(secretCall) { FinishReason = ChatFinishReason.ToolCalls });
            });

        var toolInvoker = new Mock<IToolInvoker>();
        toolInvoker
            .Setup(invoker => invoker.InvokeAsync(It.IsAny<ToolInvocationContext>(), It.IsAny<CancellationToken>()))
            .Returns((ToolInvocationContext context, CancellationToken _) =>
                ValueTask.FromResult(new ToolInvocationResult(context.ToolUseId, "secret-value")));

        var runStore = new InMemoryRunStore();
        var registry = new InMemoryAgentRegistry([parent, child]);
        eventBus ??= new InMemoryRunEventBus();
        var chatStore = new Lari.AI.Runtime.Conversations.Infrastructure.InMemory.InMemoryChatStore();
        InMemoryAgentRuntime CreateRuntime() => new(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(client.Object),
            toolInvoker: toolInvoker.Object,
            runStore: runStore,
            runEventBus: eventBus,
            sessionStore: chatStore,
            messageStore: chatStore,
            continuationDispatcher: continuationDispatcher,
            noticeLocalizer: noticeLocalizer);

        return new ApprovalDelegationScenario(parent, CreateRuntime(), runStore, delegationResults, CreateRuntime, eventBus) { ModelCalls = modelCalls };
    }

    private static string? FindFunctionResult(IEnumerable<ChatMessage> messages, string callId)
        => messages
            .SelectMany(message => message.Contents)
            .OfType<FunctionResultContent>()
            .FirstOrDefault(result => result.CallId == callId)
            ?.Result?.ToString();

    private sealed record ApprovalDelegationScenario(
        AgentDefinition Parent,
        InMemoryAgentRuntime Runtime,
        InMemoryRunStore RunStore,
        List<string> DelegationResults,
        Func<InMemoryAgentRuntime> CreateRuntime,
        Lari.AI.Core.Runs.Ports.IRunEventBus EventBus)
    {
        /// <summary>One entry per model call, naming who made it ("parent" or "child").</summary>
        public List<string> ModelCalls { get; init; } = [];
    }

    /// <summary>Lets a test hold the parent inside its model call: <see cref="Entered"/> fires, then the call waits for <see cref="Release"/>.</summary>
    private sealed class ParentGate
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>A clock that moves only when the test advances it.</summary>
    private sealed class SteppedTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private long _ticks = start.UtcTicks;

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    private static async Task WaitForHeartbeatAsync(
        InMemoryRunStore runStore, AgentRunId runId, DateTimeOffset reading, CancellationToken cancellationToken)
    {
        // Bounded generously: a healthy parent renews every 20 ms, so this ends in a few milliseconds, even on a busy machine.
        var deadline = DateTimeOffset.UtcNow.AddSeconds(60);
        while ((await runStore.GetAsync(runId, string.Empty, cancellationToken))!.LastHeartbeatAt is not { } beat || beat < reading)
        {
            Assert.True(DateTimeOffset.UtcNow < deadline, $"The parent run recorded no heartbeat at or after {reading:O}.");
            await Task.Delay(5, cancellationToken);
        }
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> GatedStream(
        IAsyncEnumerable<ChatResponseUpdate> inner,
        ParentGate gate)
    {
        gate.Entered.TrySetResult();
        await gate.Release.Task;
        await foreach (var update in inner)
        {
            yield return update;
        }
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> FailingStream(string message)
    {
        await Task.Yield();
        throw new InvalidOperationException(message);
#pragma warning disable CS0162
        yield break;
#pragma warning restore CS0162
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

    private static async IAsyncEnumerable<ChatResponseUpdate> GatedAsyncEnumerable(
        ChatResponse response,
        Task gate)
    {
        await foreach (var update in ToAsyncEnumerable(response))
        {
            yield return update;
        }

        await gate;
    }

    private static ChatResponse CreateDelegationResponse(
        string callId,
        string toolName,
        string task)
    {
        var message = new ChatMessage(ChatRole.Assistant, (string?)null);
        message.Contents.Add(new FunctionCallContent(
            callId,
            toolName,
            new Dictionary<string, object?> { ["task"] = task }));
        return new ChatResponse(message) { FinishReason = ChatFinishReason.ToolCalls };
    }

    private sealed class NamedOnlyChatClientProvider(
        IChatClient client,
        string registeredName) : IChatClientProvider
    {
        public List<string?> RequestedNames { get; } = [];

        public IChatClient? GetClient(string? name = null)
        {
            RequestedNames.Add(name);
            return string.Equals(name, registeredName, StringComparison.OrdinalIgnoreCase)
                ? client
                : null;
        }

        public IReadOnlyList<string> GetRegisteredClientNames() => [registeredName];
    }
}

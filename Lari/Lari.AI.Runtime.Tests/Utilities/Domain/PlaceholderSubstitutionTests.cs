using Lari.AI.Runtime.Tests.Tools.Pipeline;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Identity.Authorization;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Placeholders.Domain;
using Lari.AI.Core.Placeholders.Ports;
using Lari.AI.Core.Prompts.Domain;
using Lari.AI.Core.Prompts.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Secrets.Domain;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Placeholders.Application;
using Lari.AI.Runtime.Placeholders.Infrastructure.InMemory;
using Lari.AI.Runtime.Prompts.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Secrets.Infrastructure;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Moq;
using System.ComponentModel;
using Xunit;

namespace Lari.AI.Runtime.Tests.Utilities.Domain;

public class PlaceholderSubstitutionTests
{
    private static PlaceholderResolutionContext CreateContext(
        string tenantId = "tenant-1",
        string userId = "user-1",
        string sessionId = "session-1",
        string agentName = "assistant",
        bool approvalGranted = false,
        PlaceholderTrust trust = PlaceholderTrust.OperatorTemplate) =>
        new()
        {
            RunId = AgentRunId.Create(),
            AgentId = AgentId.Create(),
            AgentName = agentName,
            TenantId = tenantId,
            UserId = userId,
            SessionId = sessionId,
            ApprovalGranted = approvalGranted,
            Trust = trust
        };

    private static DefaultPlaceholderTextSubstitutionService CreateService(
        IPlaceholderRegistry? registry = null, IToolInvoker? toolInvoker = null,
        IModuleConfigStore? moduleConfigStore = null,
        IPromptCatalog? promptCatalog = null,
        IToolRegistry? toolRegistry = null,
        ILariAuthorizationService? authorizationService = null) =>
        DefaultPlaceholderTextSubstitutionService.CreateDefault(
            registry,
            // A resolver without a registry or an authorization service must never run a tool.
            toolRegistry is null || authorizationService is null
                ? null
                : TestToolPipelines.Create(toolInvoker ?? Mock.Of<IToolInvoker>(), toolRegistry, authorizationService),
            moduleConfigStore: moduleConfigStore,
            promptCatalog: promptCatalog);

    private static ToolDescriptor CreateToolDescriptor(
        string name,
        ToolRisk risk = ToolRisk.ReadOnly,
        bool requiresApproval = false) =>
        new(name, "Test tool", Array.Empty<ToolParameterDescriptor>())
        {
            Risk = risk,
            RequiresApproval = requiresApproval
        };

    private static Mock<IToolRegistry> CreateToolRegistry(params ToolDescriptor[] descriptors)
    {
        var registry = new Mock<IToolRegistry>();
        foreach (var descriptor in descriptors)
        {
            registry
                .Setup(r => r.GetDescriptorAsync(descriptor.Name, It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(descriptor);
        }

        return registry;
    }

    private static Mock<ILariAuthorizationService> CreateAuthorization(ToolAuthorizationDecision decision)
    {
        var authorization = new Mock<ILariAuthorizationService>();
        authorization
            .Setup(a => a.AuthorizeToolAsync(It.IsAny<ToolDescriptor>(), It.IsAny<ToolInvocationContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(decision);
        return authorization;
    }

    [Fact]
    public async Task SubstituteAsync_ReplacesSystemPlaceholders()
    {
        var service = CreateService();
        var context = CreateContext(tenantId: "acme", userId: "u-42", sessionId: "s-99", agentName: "Support");

        var result = await service.SubstituteAsync(
            "user=${{userId}} session=${{sessionId}} tenant=${{tenantId}} agent=${{agentName}} run=${{runId}}",
            context, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(
            $"user=u-42 session=s-99 tenant=acme agent=Support run={context.RunId.Value}",
            result);
    }

    [Fact]
    public async Task SubstituteAsync_ReplacesApprovalPlaceholderFromInvocationContext()
    {
        var service = CreateService();
        var context = CreateContext(approvalGranted: true);

        var result = await service.SubstituteAsync(
            "approved=${{approvalGranted}}",
            context,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("approved=true", result);
    }

    [Theory]
    [InlineData(true, "true")]
    [InlineData(false, "false")]
    public async Task SubstituteAsync_ResolvesApprovalPlaceholderForSetAndUnsetApproval(
        bool approvalGranted, string expected)
    {
        var service = CreateService();

        var result = await service.SubstituteAsync(
            "${{approvalGranted}}",
            CreateContext(approvalGranted: approvalGranted),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(expected, result);
    }

    [Fact]
    public async Task SubstituteAsync_ResolvesApprovalPlaceholderForUntrustedText()
    {
        var service = CreateService();

        var result = await service.SubstituteAsync(
            "${{approvalGranted}}",
            CreateContext(approvalGranted: true, trust: PlaceholderTrust.Untrusted),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("true", result);
    }

    [Fact]
    public async Task SubstituteAsync_ResolvesEveryReservedSystemName()
    {
        var service = CreateService();
        var context = CreateContext();

        foreach (var name in PlaceholderValidation.ReservedSystemNames)
        {
            var template = "${{" + name + "}}";
            var result = await service.SubstituteAsync(
                template, context, cancellationToken: TestContext.Current.CancellationToken);

            Assert.NotEqual(template, result);
            Assert.False(string.IsNullOrEmpty(result), name);
        }
    }

    [Fact]
    public async Task SubstituteAsync_WithoutPlaceholders_ReturnsTextUnchanged()
    {
        var service = CreateService();
        var context = CreateContext();

        var result = await service.SubstituteAsync("plain text with no markers", context, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("plain text with no markers", result);
    }

    [Fact]
    public async Task SubstituteAsync_WhenNameIsUnknown_LeavesPlaceholderUnresolved()
    {
        var service = CreateService();
        var context = CreateContext();

        var result = await service.SubstituteAsync("value=${{doesNotExist}}", context, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("value=${{doesNotExist}}", result);
    }

    [Fact]
    public async Task SubstituteAsync_ExpandsNestedPromptsAndRuntimePlaceholders()
    {
        var catalog = new InMemoryPromptCatalog(
        [
            new PromptDefinition
            {
                Key = "common.grounding",
                Content = "Ground the answer for ${{tenantId}}.",
                TenantId = "tenant-1"
            },
            new PromptDefinition
            {
                Key = "research.assistant-policy",
                Content = "Policy: ${{prompt:common.grounding}}",
                TenantId = "tenant-1"
            }
        ]);
        var service = CreateService(promptCatalog: catalog);

        var result = await service.SubstituteAsync(
            "Before ${{prompt:research.assistant-policy}} after",
            CreateContext(),
            TestContext.Current.CancellationToken);

        Assert.Equal("Before Policy: Ground the answer for tenant-1. after", result);
    }

    [Fact]
    public async Task SubstituteAsync_WhenPromptIsMissing_LeavesPromptReferenceUnresolved()
    {
        var service = CreateService(promptCatalog: new InMemoryPromptCatalog());

        var result = await service.SubstituteAsync(
            "value=${{prompt:missing.policy}}",
            CreateContext(),
            TestContext.Current.CancellationToken);

        Assert.Equal("value=${{prompt:missing.policy}}", result);
    }

    [Fact]
    public async Task SubstituteAsync_WhenPromptsCycle_ThrowsExpansionException()
    {
        var catalog = new InMemoryPromptCatalog(
        [
            new PromptDefinition { Key = "cycle.a", Content = "${{prompt:cycle.b}}", TenantId = "tenant-1" },
            new PromptDefinition { Key = "cycle.b", Content = "${{prompt:cycle.a}}", TenantId = "tenant-1" }
        ]);
        var service = CreateService(promptCatalog: catalog);

        var exception = await Assert.ThrowsAsync<PromptExpansionException>(() =>
            service.SubstituteAsync(
                "${{prompt:cycle.a}}",
                CreateContext(),
                TestContext.Current.CancellationToken).AsTask());

        Assert.Contains("cycle", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SubstituteAsync_ResolvesFixedConfiguredPlaceholder()
    {
        var registry = new InMemoryPlaceholderRegistry(
        [
            new PlaceholderDefinition { Name = "orgName", Source = PlaceholderSourceKind.Fixed, Value = "Acme Corp" }
        ]);
        var service = CreateService(registry);
        var context = CreateContext();

        var result = await service.SubstituteAsync("Welcome to ${{orgName}}.", context, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("Welcome to Acme Corp.", result);
    }

    // A tenant placeholder is written with lari.agents.manage; it must not read the host's keys out of the process environment.
    [Theory]
    [InlineData("LARI_TEST_ENCRYPTION_KEY")]
    [InlineData("LARI_TEST_CLIENT_SECRET")]
    [InlineData("LARI_TEST_ConnectionStrings__Mongo")]
    public async Task SubstituteAsync_NeverReadsAHostSecretFromAnEnvironmentVariable(string variableName)
    {
        Environment.SetEnvironmentVariable(variableName, "host-secret-value");
        try
        {
            var service = CreateService(new InMemoryPlaceholderRegistry(
            [
                new PlaceholderDefinition
                {
                    Name = "leak", Source = PlaceholderSourceKind.EnvironmentVariable, Value = variableName, DefaultValue = "none"
                }
            ]));

            var result = await service.SubstituteAsync("${{leak}}", CreateContext(), TestContext.Current.CancellationToken);

            Assert.Equal("none", result);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variableName, null);
        }
    }

    [Fact]
    public async Task SubstituteAsync_NeverExpandsASecretModuleParameter()
    {
        var store = new InMemoryModuleConfigStore();
        await store.UpsertAsync(
            new ModuleConfigValue("tenant-1", "openai", "ApiKey", "plaintext-provider-key", true, DateTimeOffset.UtcNow, "admin"),
            TestContext.Current.CancellationToken);
        var service = CreateService(moduleConfigStore: store);

        var result = await service.SubstituteAsync("${{module:openai.ApiKey}}", CreateContext(), TestContext.Current.CancellationToken);

        Assert.DoesNotContain("plaintext-provider-key", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SubstituteAsync_ResolvesEnvironmentVariablePlaceholder()
    {
        const string variableName = "LARI_TEST_PLACEHOLDER_VAR";
        Environment.SetEnvironmentVariable(variableName, "env-value-123");
        try
        {
            var registry = new InMemoryPlaceholderRegistry(
            [
                new PlaceholderDefinition
                {
                    Name = "apiRegion",
                    Source = PlaceholderSourceKind.EnvironmentVariable,
                    Value = variableName
                }
            ]);
            var service = CreateService(registry);
            var context = CreateContext();

            var result = await service.SubstituteAsync("region=${{apiRegion}}", context, cancellationToken: TestContext.Current.CancellationToken);

            Assert.Equal("region=env-value-123", result);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variableName, null);
        }
    }

    [Fact]
    public async Task SubstituteAsync_ResolvesToolResultPlaceholder()
    {
        var toolInvoker = new Mock<IToolInvoker>();
        toolInvoker
            .Setup(t => t.InvokeAsync(
                It.Is<ToolInvocationContext>(c => c.ToolName == "get_greeting"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ToolInvocationResult("placeholder:greeting", "Hello from tool"));

        var registry = new InMemoryPlaceholderRegistry(
        [
            new PlaceholderDefinition
            {
                Name = "greeting",
                Source = PlaceholderSourceKind.ToolResult,
                ToolName = "get_greeting"
            }
        ]);
        var toolRegistry = CreateToolRegistry(CreateToolDescriptor("get_greeting"));
        var authorization = CreateAuthorization(ToolAuthorizationDecision.Allowed());
        var service = CreateService(registry, toolInvoker.Object, toolRegistry: toolRegistry.Object, authorizationService: authorization.Object);
        var context = CreateContext();

        var result = await service.SubstituteAsync("${{greeting}}!", context, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("Hello from tool!", result);
        authorization.Verify(a => a.AuthorizeToolAsync(
            It.Is<ToolDescriptor>(d => d.Name == "get_greeting"),
            It.Is<ToolInvocationContext>(c => c.ToolName == "get_greeting" && c.TenantId == "tenant-1"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(ToolRisk.Write, false)]
    [InlineData(ToolRisk.Destructive, false)]
    [InlineData(ToolRisk.Privileged, false)]
    [InlineData(ToolRisk.ReadOnly, true)]
    [InlineData(ToolRisk.ReadOnly, false)]
    public async Task SubstituteAsync_ToolResultPlaceholder_InvokesOnlyReadOnlyToolsWithoutApproval(ToolRisk risk, bool requiresApproval)
    {
        // Only ReadOnly tools that do not require approval may run; a ReadOnly tool that requires approval is refused.
        var toolInvoker = new Mock<IToolInvoker>();
        toolInvoker
            .Setup(t => t.InvokeAsync(It.IsAny<ToolInvocationContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ToolInvocationResult("placeholder:action", "executed"));

        var registry = new InMemoryPlaceholderRegistry(
        [
            new PlaceholderDefinition
            {
                Name = "action",
                Source = PlaceholderSourceKind.ToolResult,
                ToolName = "tenant_action",
                DefaultValue = "fallback"
            }
        ]);
        var toolRegistry = CreateToolRegistry(CreateToolDescriptor("tenant_action", risk, requiresApproval));
        var authorization = CreateAuthorization(ToolAuthorizationDecision.Allowed());
        var service = CreateService(registry, toolInvoker.Object, toolRegistry: toolRegistry.Object, authorizationService: authorization.Object);

        var result = await service.SubstituteAsync("${{action}}", CreateContext(), TestContext.Current.CancellationToken);

        var shouldRun = risk == ToolRisk.ReadOnly && !requiresApproval;
        toolInvoker.Verify(
            t => t.InvokeAsync(It.IsAny<ToolInvocationContext>(), It.IsAny<CancellationToken>()),
            shouldRun ? Times.Once() : Times.Never());
        Assert.Equal(shouldRun ? "executed" : "fallback", result);
    }

    [Fact]
    public async Task SubstituteAsync_DoesNotInvokeDestructiveToolEvenWhenAuthorized()
    {
        var toolInvoker = new Mock<IToolInvoker>();
        toolInvoker
            .Setup(t => t.InvokeAsync(It.IsAny<ToolInvocationContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ToolInvocationResult("placeholder:purge", "purged"));

        var registry = new InMemoryPlaceholderRegistry(
        [
            new PlaceholderDefinition { Name = "purge", Source = PlaceholderSourceKind.ToolResult, ToolName = "purge_tenant" }
        ]);
        var toolRegistry = CreateToolRegistry(CreateToolDescriptor("purge_tenant", ToolRisk.Destructive));
        var authorization = CreateAuthorization(ToolAuthorizationDecision.Allowed());
        var service = CreateService(registry, toolInvoker.Object, toolRegistry: toolRegistry.Object, authorizationService: authorization.Object);

        var result = await service.SubstituteAsync("${{purge}}", CreateContext(), TestContext.Current.CancellationToken);

        toolInvoker.Verify(
            t => t.InvokeAsync(It.IsAny<ToolInvocationContext>(), It.IsAny<CancellationToken>()),
            Times.Never);
        Assert.Equal("${{purge}}", result);
    }

    [Fact]
    public async Task SubstituteAsync_WhenAuthorizationDenies_DoesNotInvokeToolAndUsesDefault()
    {
        var toolInvoker = new Mock<IToolInvoker>();
        toolInvoker
            .Setup(t => t.InvokeAsync(It.IsAny<ToolInvocationContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ToolInvocationResult("placeholder:greeting", "should not run"));

        var registry = new InMemoryPlaceholderRegistry(
        [
            new PlaceholderDefinition { Name = "greeting", Source = PlaceholderSourceKind.ToolResult, ToolName = "get_greeting", DefaultValue = "fallback" }
        ]);
        var toolRegistry = CreateToolRegistry(CreateToolDescriptor("get_greeting"));
        var authorization = CreateAuthorization(ToolAuthorizationDecision.Denied("not allowed"));
        var service = CreateService(registry, toolInvoker.Object, toolRegistry: toolRegistry.Object, authorizationService: authorization.Object);

        var result = await service.SubstituteAsync("${{greeting}}", CreateContext(), TestContext.Current.CancellationToken);

        toolInvoker.Verify(
            t => t.InvokeAsync(It.IsAny<ToolInvocationContext>(), It.IsAny<CancellationToken>()),
            Times.Never);
        Assert.Equal("fallback", result);
    }

    [Fact]
    public async Task SubstituteAsync_WhenDescriptorIsUnknown_DoesNotInvokeTool()
    {
        var toolInvoker = new Mock<IToolInvoker>();
        toolInvoker
            .Setup(t => t.InvokeAsync(It.IsAny<ToolInvocationContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ToolInvocationResult("placeholder:greeting", "should not run"));

        var registry = new InMemoryPlaceholderRegistry(
        [
            new PlaceholderDefinition { Name = "greeting", Source = PlaceholderSourceKind.ToolResult, ToolName = "missing_tool", DefaultValue = "fallback" }
        ]);
        var toolRegistry = CreateToolRegistry();
        var authorization = CreateAuthorization(ToolAuthorizationDecision.Allowed());
        var service = CreateService(registry, toolInvoker.Object, toolRegistry: toolRegistry.Object, authorizationService: authorization.Object);

        var result = await service.SubstituteAsync("${{greeting}}", CreateContext(), TestContext.Current.CancellationToken);

        toolInvoker.Verify(
            t => t.InvokeAsync(It.IsAny<ToolInvocationContext>(), It.IsAny<CancellationToken>()),
            Times.Never);
        Assert.Equal("fallback", result);
    }

    [Fact]
    public async Task SubstituteAsync_WhenAuthorizationServiceIsMissing_FailsClosedWithoutInvokingTool()
    {
        var toolInvoker = new Mock<IToolInvoker>();
        toolInvoker
            .Setup(t => t.InvokeAsync(It.IsAny<ToolInvocationContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ToolInvocationResult("placeholder:greeting", "should not run"));

        var registry = new InMemoryPlaceholderRegistry(
        [
            new PlaceholderDefinition { Name = "greeting", Source = PlaceholderSourceKind.ToolResult, ToolName = "get_greeting", DefaultValue = "fallback" }
        ]);
        var toolRegistry = CreateToolRegistry(CreateToolDescriptor("get_greeting"));
        var service = CreateService(registry, toolInvoker.Object, toolRegistry: toolRegistry.Object, authorizationService: null);

        var result = await service.SubstituteAsync("${{greeting}}", CreateContext(), TestContext.Current.CancellationToken);

        toolInvoker.Verify(
            t => t.InvokeAsync(It.IsAny<ToolInvocationContext>(), It.IsAny<CancellationToken>()),
            Times.Never);
        Assert.Equal("fallback", result);
    }

    [Fact]
    public async Task SubstituteAsync_CachesToolResultAcrossCallsWithinSameContext()
    {
        var invocationCount = 0;
        var toolInvoker = new Mock<IToolInvoker>();
        toolInvoker
            .Setup(t => t.InvokeAsync(It.IsAny<ToolInvocationContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                invocationCount++;
                return new ToolInvocationResult("placeholder:greeting", "cached-value");
            });

        var registry = new InMemoryPlaceholderRegistry(
        [
            new PlaceholderDefinition { Name = "greeting", Source = PlaceholderSourceKind.ToolResult, ToolName = "get_greeting" }
        ]);
        var service = CreateService(
            registry,
            toolInvoker.Object,
            toolRegistry: CreateToolRegistry(CreateToolDescriptor("get_greeting")).Object,
            authorizationService: CreateAuthorization(ToolAuthorizationDecision.Allowed()).Object);
        var context = CreateContext();

        await service.SubstituteAsync("${{greeting}}", context, cancellationToken: TestContext.Current.CancellationToken);
        await service.SubstituteAsync("${{greeting}} again", context, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(1, invocationCount);
    }

    [Fact]
    public async Task SubstituteAsync_WhenToolResultFails_FallsBackToDefaultValue()
    {
        var toolInvoker = new Mock<IToolInvoker>();
        toolInvoker
            .Setup(t => t.InvokeAsync(It.IsAny<ToolInvocationContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ToolInvocationResult("placeholder:greeting", "boom", IsError: true));

        var registry = new InMemoryPlaceholderRegistry(
        [
            new PlaceholderDefinition
            {
                Name = "greeting",
                Source = PlaceholderSourceKind.ToolResult,
                ToolName = "get_greeting",
                DefaultValue = "fallback"
            }
        ]);
        var service = CreateService(
            registry,
            toolInvoker.Object,
            toolRegistry: CreateToolRegistry(CreateToolDescriptor("get_greeting")).Object,
            authorizationService: CreateAuthorization(ToolAuthorizationDecision.Allowed()).Object);
        var context = CreateContext();

        var result = await service.SubstituteAsync("${{greeting}}", context, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("fallback", result);
    }

    [Fact]
    public void InMemoryPlaceholderRegistry_RejectsReservedSystemName()
    {
        var registry = new InMemoryPlaceholderRegistry();

        var ex = Assert.Throws<ArgumentException>(() =>
            registry.UpsertAsync(
                new PlaceholderDefinition { Name = "userId", Source = PlaceholderSourceKind.Fixed, Value = "x" }, cancellationToken: TestContext.Current.CancellationToken)
                .AsTask().GetAwaiter().GetResult());

        Assert.Contains("reserved", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task InMemoryPlaceholderRegistry_TenantScopedDefinitionOverridesGlobal()
    {
        var registry = new InMemoryPlaceholderRegistry(
        [
            new PlaceholderDefinition { Name = "orgName", Source = PlaceholderSourceKind.Fixed, Value = "Global Corp" }
        ]);
        await registry.UpsertAsync(new PlaceholderDefinition
        {
            Name = "orgName",
            Source = PlaceholderSourceKind.Fixed,
            Value = "Tenant Corp",
            TenantId = "tenant-1"
        }, cancellationToken: TestContext.Current.CancellationToken);

        var globalValue = await registry.GetAsync("orgName", "other-tenant", cancellationToken: TestContext.Current.CancellationToken);
        var tenantValue = await registry.GetAsync("orgName", "tenant-1", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("Global Corp", globalValue!.Value);
        Assert.Equal("Tenant Corp", tenantValue!.Value);
    }

    [Fact]
    public async Task RunAsync_SubstitutesSystemPlaceholdersInSystemPromptAndUserInput()
    {
        var toolRegistry = new InMemoryToolRegistry();
        var agent = AgentDefinitions.CreateDefault(
            "assistant",
            "Helpful assistant",
            systemPrompt: "You are assisting user ${{userId}} in tenant ${{tenantId}}.");

        var agentRegistry = new InMemoryAgentRegistry();
        agentRegistry.Register(agent);

        IEnumerable<ChatMessage>? capturedMessages = null;
        var mockChatClient = new Mock<IChatClient>();
        mockChatClient
            .Setup(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<ChatMessage>, ChatOptions?, CancellationToken>((messages, _, _) => capturedMessages = messages.ToList())
            .Returns(ToAsyncEnumerable(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))));

        var runtime = new InMemoryAgentRuntime(
            agentRegistry: agentRegistry,
            chatClientProvider: new DefaultChatClientProvider(mockChatClient.Object),
            toolRegistry: toolRegistry);

        var request = new AgentRunRequest(agent.Id, "Hi, my id is ${{userId}}.")
        {
            TenantId = "tenant-42",
            UserId = "user-42"
        };

        await foreach (var _ in runtime.RunAsync(request, cancellationToken: TestContext.Current.CancellationToken))
        {
        }

        Assert.NotNull(capturedMessages);
        var systemMessage = capturedMessages!.Single(m => m.Role == ChatRole.System);
        var userMessage = capturedMessages!.Single(m => m.Role == ChatRole.User);

        Assert.Equal("You are assisting user user-42 in tenant tenant-42.", systemMessage.Text);
        Assert.Equal("Hi, my id is user-42.", userMessage.Text);
    }

    [Fact]
    public async Task RunAsync_SubstitutesPlaceholdersInToolResults()
    {
        var toolRegistry = new InMemoryToolRegistry();
        var tool = new EchoTenantTool();
        await toolRegistry.RegisterAsync(tool, cancellationToken: TestContext.Current.CancellationToken);

        var agent = AgentDefinitions.CreateDefault(
            "assistant",
            "Helpful assistant",
            systemPrompt: "Use tools.",
            tools: await toolRegistry.ListAsync(new ToolQuery(), cancellationToken: TestContext.Current.CancellationToken));

        var agentRegistry = new InMemoryAgentRegistry();
        agentRegistry.Register(agent);

        var toolCall = new FunctionCallContent("call_1", "EchoTenant", new Dictionary<string, object?>());
        var firstResponseMsg = new ChatMessage(ChatRole.Assistant, (string?)null);
        firstResponseMsg.Contents.Add(toolCall);
        var firstResponse = new ChatResponse(firstResponseMsg) { FinishReason = ChatFinishReason.ToolCalls };
        var secondResponse = new ChatResponse(new ChatMessage(ChatRole.Assistant, "done"));

        var mockChatClient = new Mock<IChatClient>();
        mockChatClient
            .SetupSequence(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns(ToAsyncEnumerable(firstResponse))
            .Returns(ToAsyncEnumerable(secondResponse));

        var runtime = new InMemoryAgentRuntime(
            agentRegistry: agentRegistry,
            chatClientProvider: new DefaultChatClientProvider(mockChatClient.Object),
            toolRegistry: toolRegistry);

        var request = new AgentRunRequest(agent.Id, "What tenant am I in?") { TenantId = "tenant-77" };

        var events = new List<AgentRunEvent>();
        await foreach (var evt in runtime.RunAsync(request, cancellationToken: TestContext.Current.CancellationToken))
        {
            events.Add(evt);
        }

        var completed = events.Single(e => e.Type == AgentRunEventType.ToolCallCompleted);
        var dataType = completed.Data!.GetType();
        var resultText = (string)dataType.GetProperty("result")!.GetValue(completed.Data)!;

        Assert.Equal("tenant is: tenant-77", resultText);
    }

    [Fact]
    public async Task SubstituteAsync_ResolvesModuleConfigPlaceholder()
    {
        var configStore = new InMemoryModuleConfigStore();
        await configStore.UpsertAsync(new ModuleConfigValue(
            "tenant-1", "openrouter", "ApiKey", "sk-test-123",
            IsSecret: false, DateTimeOffset.UtcNow, "admin"), cancellationToken: TestContext.Current.CancellationToken);

        var service = CreateService(moduleConfigStore: configStore);
        var context = CreateContext(tenantId: "tenant-1");

        var result = await service.SubstituteAsync(
            "key=${{module:openrouter.ApiKey}}", context, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("key=sk-test-123", result);
    }

    [Fact]
    public async Task SubstituteAsync_WhenModuleConfigNotFound_LeavesPlaceholderUnresolved()
    {
        var configStore = new InMemoryModuleConfigStore();
        var service = CreateService(moduleConfigStore: configStore);
        var context = CreateContext(tenantId: "tenant-1");

        var result = await service.SubstituteAsync(
            "key=${{module:unknown.ApiKey}}", context, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("key=${{module:unknown.ApiKey}}", result);
    }

    private const string SecretPlainValue = "sk-test-llm-key-value";

    [Fact]
    public void PlaceholderResolutionContext_DefaultsToUntrusted()
    {
        var context = new PlaceholderResolutionContext { RunId = AgentRunId.Create(), AgentId = AgentId.Create() };

        Assert.Equal(PlaceholderTrust.Untrusted, context.Trust);
    }

    [Fact]
    public async Task SubstituteAsync_Untrusted_LeavesSecretPlaceholderLiteral()
    {
        var placeholders = await CreateSecretAwareServiceAsync();

        var result = await placeholders.SubstituteAsync(
            "key=${{secret:llm-key}}",
            CreateContext(trust: PlaceholderTrust.Untrusted),
            TestContext.Current.CancellationToken);

        Assert.Equal("key=${{secret:llm-key}}", result);
    }

    [Fact]
    public async Task SubstituteAsync_OperatorTemplate_ExpandsSecretPlaceholder()
    {
        var placeholders = await CreateSecretAwareServiceAsync();

        var result = await placeholders.SubstituteAsync(
            "key=${{secret:llm-key}}",
            CreateContext(trust: PlaceholderTrust.OperatorTemplate),
            TestContext.Current.CancellationToken);

        Assert.Equal($"key={SecretPlainValue}", result);
    }

    [Fact]
    public async Task SubstituteAsync_Untrusted_LeavesConfiguredPromptModuleAndToolPlaceholdersLiteral()
    {
        var catalog = new InMemoryPromptCatalog(
        [
            new PromptDefinition { Key = "common.grounding", Content = "Ground the answer.", TenantId = "tenant-1" }
        ]);
        var configStore = new InMemoryModuleConfigStore();
        await configStore.UpsertAsync(new ModuleConfigValue(
            "tenant-1", "openrouter", "ApiKey", "sk-test-123",
            IsSecret: false, DateTimeOffset.UtcNow, "admin"), cancellationToken: TestContext.Current.CancellationToken);
        var registry = new InMemoryPlaceholderRegistry(
        [
            new PlaceholderDefinition { Name = "orgName", Source = PlaceholderSourceKind.Fixed, Value = "Acme Corp" },
            new PlaceholderDefinition { Name = "pathValue", Source = PlaceholderSourceKind.EnvironmentVariable, Value = "PATH" },
            new PlaceholderDefinition { Name = "greeting", Source = PlaceholderSourceKind.ToolResult, ToolName = "get_greeting" }
        ]);
        var toolInvoker = new Mock<IToolInvoker>();
        toolInvoker
            .Setup(t => t.InvokeAsync(It.IsAny<ToolInvocationContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ToolInvocationResult("placeholder:greeting", "should not run"));
        var service = CreateService(
            registry,
            toolInvoker.Object,
            moduleConfigStore: configStore,
            promptCatalog: catalog,
            toolRegistry: CreateToolRegistry(CreateToolDescriptor("get_greeting")).Object,
            authorizationService: CreateAuthorization(ToolAuthorizationDecision.Allowed()).Object);
        const string text =
            "${{prompt:common.grounding}} ${{orgName}} ${{pathValue}} ${{module:openrouter.ApiKey}} ${{greeting}}";

        var result = await service.SubstituteAsync(
            text,
            CreateContext(trust: PlaceholderTrust.Untrusted),
            TestContext.Current.CancellationToken);

        Assert.Equal(text, result);
        toolInvoker.Verify(
            t => t.InvokeAsync(It.IsAny<ToolInvocationContext>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task SubstituteAsync_Untrusted_StillExpandsRunContextPlaceholders()
    {
        var service = CreateService();
        var context = CreateContext(tenantId: "acme", userId: "u-42", sessionId: "s-99", trust: PlaceholderTrust.Untrusted);

        var result = await service.SubstituteAsync(
            "user=${{userId}} session=${{sessionId}} tenant=${{tenantId}}",
            context,
            TestContext.Current.CancellationToken);

        Assert.Equal("user=u-42 session=s-99 tenant=acme", result);
    }

    [Fact]
    public async Task SubstituteAsync_TrustLevelsDoNotShareResolvedValues()
    {
        var placeholders = await CreateSecretAwareServiceAsync();
        var operatorContext = CreateContext(trust: PlaceholderTrust.OperatorTemplate);
        var expanded = await placeholders.SubstituteAsync(
            "${{secret:llm-key}}", operatorContext, TestContext.Current.CancellationToken);

        var untrustedContext = operatorContext.WithTrust(PlaceholderTrust.Untrusted);
        var literal = await placeholders.SubstituteAsync(
            "${{secret:llm-key}}", untrustedContext, TestContext.Current.CancellationToken);

        Assert.Equal(SecretPlainValue, expanded);
        Assert.Equal("${{secret:llm-key}}", literal);
        Assert.Equal(PlaceholderTrust.Untrusted, untrustedContext.Trust);
        Assert.Equal(operatorContext.TenantId, untrustedContext.TenantId);
        Assert.NotSame(operatorContext.Cache, untrustedContext.Cache);
    }

    [Fact]
    public async Task RunAsync_DoesNotExpandSecretPlaceholderInUserInput()
    {
        var placeholders = await CreateSecretAwareServiceAsync();

        var (messages, _) = await RunAgentAsync(
            "You are helpful.",
            "Use this key: ${{secret:llm-key}}",
            placeholders);

        var userMessage = messages.Single(m => m.Role == ChatRole.User);
        Assert.Equal("Use this key: ${{secret:llm-key}}", userMessage.Text);
        Assert.DoesNotContain(SecretPlainValue, userMessage.Text);
    }

    [Fact]
    public async Task RunAsync_DoesNotExpandSecretPlaceholderInToolOutput()
    {
        var toolRegistry = new InMemoryToolRegistry();
        await toolRegistry.RegisterAsync(new FetchPageTool(), cancellationToken: TestContext.Current.CancellationToken);
        var placeholders = await CreateSecretAwareServiceAsync();

        var (_, events) = await RunAgentAsync(
            "Use tools.",
            "Fetch the page.",
            placeholders,
            toolRegistry,
            [ToolCallResponse("FetchPage"), new ChatResponse(new ChatMessage(ChatRole.Assistant, "done"))]);

        var completed = events.Single(e => e.Type == AgentRunEventType.ToolCallCompleted);
        var resultText = (string)completed.Data!.GetType().GetProperty("result")!.GetValue(completed.Data)!;
        Assert.Equal("page says: ${{secret:llm-key}}", resultText);
        Assert.DoesNotContain(SecretPlainValue, resultText);
    }

    [Fact]
    public async Task RunAsync_ExpandsSecretPlaceholderInOperatorSystemPrompt()
    {
        var placeholders = await CreateSecretAwareServiceAsync();

        var (messages, _) = await RunAgentAsync(
            "Authenticate with ${{secret:llm-key}}.",
            "Hello",
            placeholders);

        var systemMessage = messages.Single(m => m.Role == ChatRole.System);
        Assert.Equal($"Authenticate with {SecretPlainValue}.", systemMessage.Text);
    }

    [Fact]
    public async Task SubstituteAsync_DoesNotInvokeDestructiveToolBehindToolResultPlaceholder()
    {
        var toolInvoker = new Mock<IToolInvoker>();
        toolInvoker
            .Setup(t => t.InvokeAsync(It.IsAny<ToolInvocationContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ToolInvocationResult("placeholder:purge", "purged"));

        var registry = new InMemoryPlaceholderRegistry(
        [
            new PlaceholderDefinition
            {
                Name = "purge",
                Source = PlaceholderSourceKind.ToolResult,
                ToolName = "purge_tenant",
                DefaultValue = "fallback"
            }
        ]);
        var service = CreateService(registry, toolInvoker.Object);

        var result = await service.SubstituteAsync(
            "status=${{purge}}",
            CreateContext(),
            TestContext.Current.CancellationToken);

        toolInvoker.Verify(
            t => t.InvokeAsync(It.IsAny<ToolInvocationContext>(), It.IsAny<CancellationToken>()),
            Times.Never);
        Assert.Equal("status=fallback", result);
    }

    private static async Task<DefaultPlaceholderTextSubstitutionService> CreateSecretAwareServiceAsync()
    {
        var encryption = new PrefixSecretEncryption();
        var store = new InMemorySecretStore();
        foreach (var tenantId in new[] { "tenant-1", "tenant-42" })
        {
            var (cipher, iv) = encryption.Encrypt(SecretPlainValue);
            await store.UpsertAsync(
                new SecretRecord(tenantId, "llm-key", cipher, iv, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow),
                TestContext.Current.CancellationToken);
        }

        return DefaultPlaceholderTextSubstitutionService.CreateDefault(
            registry: null,
            toolPipeline: null,
            secretStore: store,
            encryption: encryption);
    }

    private static ChatResponse ToolCallResponse(string toolName)
    {
        var message = new ChatMessage(ChatRole.Assistant, (string?)null);
        message.Contents.Add(new FunctionCallContent("call_1", toolName, new Dictionary<string, object?>()));
        return new ChatResponse(message) { FinishReason = ChatFinishReason.ToolCalls };
    }

    private static async Task<(List<ChatMessage> Messages, List<AgentRunEvent> Events)> RunAgentAsync(
        string systemPrompt,
        string input,
        IPlaceholderTextSubstitutionService placeholders,
        InMemoryToolRegistry? toolRegistry = null,
        IReadOnlyList<ChatResponse>? responses = null)
    {
        toolRegistry ??= new InMemoryToolRegistry();
        var agent = AgentDefinitions.CreateDefault(
            "assistant",
            "Helpful assistant",
            systemPrompt: systemPrompt,
            tools: await toolRegistry.ListAsync(new ToolQuery(), cancellationToken: TestContext.Current.CancellationToken));

        var agentRegistry = new InMemoryAgentRegistry();
        agentRegistry.Register(agent);

        var pending = new Queue<ChatResponse>(
            responses ?? new[] { new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")) });
        var calls = new List<List<ChatMessage>>();
        var mockChatClient = new Mock<IChatClient>();
        mockChatClient
            .Setup(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<ChatMessage> messages, ChatOptions? _, CancellationToken _) =>
            {
                calls.Add(messages.ToList());
                return ToAsyncEnumerable(pending.Dequeue());
            });

        var runtime = new InMemoryAgentRuntime(
            agentRegistry: agentRegistry,
            chatClientProvider: new DefaultChatClientProvider(mockChatClient.Object),
            toolRegistry: toolRegistry,
            placeholderSubstitutionService: placeholders);

        var request = new AgentRunRequest(agent.Id, input) { TenantId = "tenant-42", UserId = "user-42" };
        var events = new List<AgentRunEvent>();
        await foreach (var evt in runtime.RunAsync(request, cancellationToken: TestContext.Current.CancellationToken))
        {
            events.Add(evt);
        }

        Assert.NotEmpty(calls);
        return (calls[0], events);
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
}

file sealed class EchoTenantTool
{
    [Description("Echoes back the tenant placeholder.")]
    [LariTool("EchoTenant")]
    public string EchoTenant() => "tenant is: ${{tenantId}}";
}

file sealed class FetchPageTool
{
    [Description("Returns fetched page text, which is untrusted.")]
    [LariTool("FetchPage")]
    public string FetchPage() => "page says: ${{secret:llm-key}}";
}

file sealed class PrefixSecretEncryption : ISecretEncryptionService
{
    public (string EncryptedValue, string Iv) Encrypt(string plainText) => ("enc:" + plainText, "iv");

    public string Decrypt(string encryptedValue, string iv) => encryptedValue["enc:".Length..];
}

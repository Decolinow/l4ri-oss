using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Documents;
using Lari.AI.Documents.Chunking;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Modules.Application;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Lari.AI.Runtime.Tests.Retrieval.Domain;
using Lari.AI.VectorStorage.InMemory.Storage;
using Lari.AI.Core.Runs.Domain;
using Microsoft.Extensions.AI;
using Moq;
using System.Text.Json;
using Xunit;

namespace Lari.AI.Runtime.Tests.Modules.Domain;

/// <summary>
/// R5.4: the four module-enforcement points (tools,
/// agents, RAG, model clients) each have unit/integration coverage
/// individually, but nothing proved the full tenant lifecycle behaves
/// correctly across all of them in <em>sequence</em> â€” the kind of test
/// that would catch one enforcement point silently falling out of sync
/// with the others after a future refactor.
///
/// <c>WebApplicationFactory</c> host-startup remains blocked in this
/// sandbox (the known <c>UseExceptionHandler</c> limitation noted
/// elsewhere in the current capability behavior), so this wires the real domain-layer
/// decorators directly instead of going through HTTP â€” the acceptance bar
/// is "all four enforcement points, same tenant, enableâ†’useâ†’disableâ†’
/// confirm-rejected," which doesn't require an HTTP round trip to prove.
/// "Run it successfully" is scoped to what enforcement actually gates: a
/// resolvable, correctly-routed <see cref="IChatClient"/> for the agent's
/// configured provider â€” exercising the full agent-run orchestrator/tool
/// loop needs a real or mocked LLM, an orthogonal concern already covered
/// by <c>SingleNodeAgentRunOrchestratorTests</c>/<c>DistributedAgentRunOrchestratorTests</c>.
/// </summary>
public sealed class EndToEndModuleEnforcementTests
{
    private const string TenantId = "tenant-e2e";
    private const string ProviderModuleName = "e2e-test-provider";
    private const string VectorModuleName = "in-memory-vector";

    [Fact]
    public async Task FullTenantLifecycle_EnableUseDisableConfirmRejected_AcrossAllFourEnforcementPoints()
    {
        // --- Wiring: real decorators, one real VectorStorage module ---
        var moduleRegistry = new InMemoryModuleRegistry([
            new ModuleDescriptor(ProviderModuleName, ModuleCategory.ModelProvider, "E2E Test Provider")
            {
                Parameters = [new ModuleParameterDefinition("ApiKey", "API Key", null, IsRequired: true, IsSecret: false, DefaultValue: "test-key")]
            },
            new ModuleDescriptor(VectorModuleName, ModuleCategory.VectorStorage, "In-Memory Vector Store")
            {
                Parameters = [new ModuleParameterDefinition("Mode", "Mode", null, IsRequired: false, IsSecret: false, DefaultValue: "in-process")]
            }
        ]);
        var enablement = new InMemoryModuleEnablementStore();
        var configStore = new InMemoryModuleConfigStore();

        var chatClientFactory = new RecordingChatClientFactory(ProviderModuleName);
        var chatClients = new TenantAwareChatClientProvider(
            new DefaultChatClientProvider(), enablement, [chatClientFactory], configStore,
            encryptionService: null, moduleRegistry);

        var agents = new ModuleGatedAgentRegistry(new InMemoryAgentRegistry(), enablement);

        var toolInner = new FakeToolRegistry(new ToolDescriptor(
            "provider_tool", "test tool owned by the provider module", [])
        {
            OwnerModule = ProviderModuleName
        });
        var tools = new ModuleGatedToolRegistry(toolInner, enablement);

        var vectorStore = new InMemoryVectorStore();
        var vectorStoreFactory = new InMemoryVectorStoreFactory(vectorStore);
        var activeVectorStoreProvider = new DefaultActiveVectorStoreProvider(moduleRegistry, enablement, configStore);
        var vectorStoreResolver = new TenantAwareVectorStoreResolver(
            vectorStore, activeVectorStoreProvider, [vectorStoreFactory], configStore,
            encryptionService: null, moduleRegistry);
        var embeddings = new CapturingEmbeddingGenerator();
        var ragCatalog = new ModuleGatedRagCatalogStore(new InMemoryRagCatalogStore(), moduleRegistry, enablement);
        var rag = new DefaultRagManagementService(
            ragCatalog,
            vectorStore,
            new DefaultRagService(vectorStore, embeddings),
            new MarkdownAwareChunker(),
            defaultEmbeddingDimensions: 2,
            maxTokensPerChunk: 20,
            moduleRegistry: moduleRegistry,
            moduleEnablementStore: enablement,
            activeVectorStoreProvider: activeVectorStoreProvider,
            vectorStoreResolver: vectorStoreResolver,
            ragServiceFactory: new DefaultRagServiceFactory(embeddings));

        // === Phase 1: enable both modules for this tenant ===
        await enablement.UpsertAsync(new ModuleEnablementRecord(
            TenantId, ProviderModuleName, true, DateTimeOffset.UtcNow, "test"), cancellationToken: TestContext.Current.CancellationToken);
        await enablement.UpsertAsync(new ModuleEnablementRecord(
            TenantId, VectorModuleName, true, DateTimeOffset.UtcNow, "test"), cancellationToken: TestContext.Current.CancellationToken);

        // === Phase 2: use â€” every enforcement point should pass ===

        // Agents: create an agent that uses the enabled provider.
        var agent = AgentDefinitions.CreateDefault(
            name: "e2e-agent", description: "test", chatClientName: ProviderModuleName) with
        {
            TenantId = TenantId
        };
        await agents.RegisterAsync(agent, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains(await agents.ListAsync(TenantId, cancellationToken: TestContext.Current.CancellationToken), a => a.Id == agent.Id);

        // Model clients: resolve the client the agent's run would use.
        var client = await chatClients.GetClientAsync(ProviderModuleName, TenantId, cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(client);

        // Tools: the provider's tool is visible.
        var toolList = await tools.ListAsync(ToolQuery.All, TenantId, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains(toolList, t => t.Name == "provider_tool");

        // RAG: ingest and query successfully.
        var collection = await rag.CreateCollectionAsync(
            TenantId, new SaveRagCollectionCommand("Docs", null, 2), cancellationToken: TestContext.Current.CancellationToken);
        var document = await rag.AddDocumentAsync(
            collection.Id,
            TenantId,
            new SaveRagDocumentCommand(
                "Doc", null, [], 3, "doc.txt", "text/plain", "alpha bravo charlie delta"), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(RagDocumentStatus.Ready, document.Status);
        var searchResults = await rag.SearchAsync(collection.Id, TenantId, "alpha", limit: 5, cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotEmpty(searchResults);

        // === Phase 3: disable both modules ===
        await enablement.UpsertAsync(new ModuleEnablementRecord(
            TenantId, ProviderModuleName, false, DateTimeOffset.UtcNow, "test"), cancellationToken: TestContext.Current.CancellationToken);
        await enablement.UpsertAsync(new ModuleEnablementRecord(
            TenantId, VectorModuleName, false, DateTimeOffset.UtcNow, "test"), cancellationToken: TestContext.Current.CancellationToken);

        // === Phase 4: confirm rejected â€” every enforcement point throws a
        // typed, actionable error (not a generic/unhandled exception) ===

        var secondAgent = AgentDefinitions.CreateDefault(
            name: "e2e-agent-2", description: "test", chatClientName: ProviderModuleName) with
        {
            TenantId = TenantId
        };
        var agentException = await Assert.ThrowsAsync<ModuleNotEnabledException>(
            () => agents.RegisterAsync(secondAgent, cancellationToken: TestContext.Current.CancellationToken).AsTask());
        Assert.Equal(ProviderModuleName, agentException.ModuleName);
        Assert.Contains(ProviderModuleName, agentException.Message);

        var clientException = await Assert.ThrowsAsync<ModuleNotEnabledException>(
            () => chatClients.GetClientAsync(ProviderModuleName, TenantId, cancellationToken: TestContext.Current.CancellationToken).AsTask());
        Assert.Equal(ProviderModuleName, clientException.ModuleName);
        Assert.Contains(ProviderModuleName, clientException.Message);

        var toolListAfterDisable = await tools.ListAsync(ToolQuery.All, TenantId, cancellationToken: TestContext.Current.CancellationToken);
        Assert.DoesNotContain(toolListAfterDisable, t => t.Name == "provider_tool");

        var ragException = await Assert.ThrowsAsync<ModuleNotEnabledException>(
            () => rag.SearchAsync(collection.Id, TenantId, "alpha", limit: 5, cancellationToken: TestContext.Current.CancellationToken).AsTask());
        Assert.Equal(VectorModuleName, ragException.ModuleName);
        Assert.Contains(VectorModuleName, ragException.Message);
    }

    [Fact]
    public async Task ModelRun_DoesNotExposeAToolWhoseModuleIsDisabledEvenIfTheAgentListsIt()
    {
        var descriptor = new ToolDescriptor("provider_tool", "test tool owned by the provider module", [])
        {
            OwnerModule = ProviderModuleName
        };
        // The module is never enabled for the tenant.
        var tools = new ModuleGatedToolRegistry(new FakeToolRegistry(descriptor), new InMemoryModuleEnablementStore());
        var agent = AgentDefinitions.CreateDefault("assistant", "Helpful assistant", tools: [descriptor]);
        var invoker = new CountingToolInvoker();

        var calls = 0;
        var chatClient = new Mock<IChatClient>();
        chatClient
            .Setup(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                calls++;
                return Stream(calls == 1
                    ? new ChatResponse(new ChatMessage(ChatRole.Assistant, string.Empty)
                    {
                        Contents = { new FunctionCallContent("call-1", "provider_tool") }
                    }) { FinishReason = ChatFinishReason.ToolCalls }
                    : new ChatResponse(new ChatMessage(ChatRole.Assistant, "Done.")));
            });

        var runtime = new InMemoryAgentRuntime(
            agentRegistry: new InMemoryAgentRegistry([agent]),
            chatClientProvider: new DefaultChatClientProvider(chatClient.Object),
            toolRegistry: tools,
            toolInvoker: invoker);

        var events = new List<AgentRunEvent>();
        await foreach (var evt in runtime.RunAsync(
            new AgentRunRequest(agent.Id, "Use the tool") { TenantId = TenantId, ExecutionMode = AgentRunExecutionMode.Model },
            TestContext.Current.CancellationToken))
        {
            events.Add(evt);
        }

        Assert.Contains(events, evt => evt.Type == AgentRunEventType.ToolAuthorizationDenied
            && JsonSerializer.Serialize(evt.Data).Contains("tool_not_visible", StringComparison.Ordinal));
        Assert.Equal(0, invoker.Calls);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Stream(ChatResponse response)
    {
        var message = response.Messages.First();
        yield return new ChatResponseUpdate
        {
            Role = message.Role,
            Contents = message.Contents,
            FinishReason = response.FinishReason
        };

        await Task.CompletedTask;
    }

    private sealed class CountingToolInvoker : IToolInvoker
    {
        public int Calls { get; private set; }

        public ValueTask<ToolInvocationResult> InvokeAsync(
            ToolInvocationContext context, CancellationToken cancellationToken = default)
        {
            Calls++;
            return ValueTask.FromResult(new ToolInvocationResult(context.ToolUseId, "ok") { ToolName = context.ToolName });
        }
    }

    private sealed class RecordingChatClientFactory(string moduleName) : IChatClientFactory
    {
        public string ModuleName => moduleName;

        public IChatClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config)
            => new FakeChatClient();
    }

    private sealed class FakeChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class FakeToolRegistry(params ToolDescriptor[] tools) : IToolRegistry
    {
        public ValueTask<IReadOnlyList<ToolDescriptor>> ListAsync(ToolQuery query, string tenantId, CancellationToken cancellationToken = default)
            => ListAsync(query, cancellationToken);

        public ValueTask<IReadOnlyList<ToolDescriptor>> ListAsync(
            ToolQuery query, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<ToolDescriptor>>(tools);

        public ValueTask<ToolDescriptor?> GetDescriptorAsync(
            string name, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(tools.FirstOrDefault(t => t.Name == name));

        public ValueTask<ToolDescriptor?> GetDescriptorAsync(
            string name, string tenantId, CancellationToken cancellationToken = default)
            => GetDescriptorAsync(name, cancellationToken);
    }
}

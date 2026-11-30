using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Documents;
using Lari.AI.Documents.Chunking;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Lari.AI.Runtime.Tests.Retrieval.Domain;
using Microsoft.Extensions.AI;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Memory.Application;
using Lari.AI.Runtime.Retrieval.Application;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.DependencyInjection;

public sealed class RetrievalRuntimeServiceExtensionsTests
{
    [Fact]
    public void RegistersGenericRetrievalServicesAndVectorBackendOnce()
    {
        var services = new ServiceCollection();
        services.AddLariInMemoryFullTextMemoryBackend();

        services.AddLariRetrievalRuntimeServices(embeddingDimensions: 768, maxTokensPerChunk: 320);
        services.AddLariRetrievalRuntimeServices(embeddingDimensions: 768, maxTokensPerChunk: 320);

        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IRagService));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IVectorStoreResolver));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IRagServiceFactory));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IRagManagementService));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IImportDocumentsService));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IRagDocumentPreviewService));
        Assert.Equal(2, services.Count(descriptor => descriptor.ServiceType == typeof(IMemoryBackend)));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IActiveVectorStoreProvider));
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IGraphStoreResolver));
    }

    [Fact]
    public void PreservesHostRagManagementAndPreviewSettings()
    {
        var hostManagement = Mock.Of<IRagManagementService>();
        var previewSettings = new RagDocumentPreviewSettings { MaxPreviewChunks = 7 };
        var suggestionSettings = new RagMetadataSuggestionSettings { MaxKeywords = 6 };
        var services = new ServiceCollection();
        services.AddSingleton<IRagManagementService>(hostManagement);

        services.AddLariRetrievalRuntimeServices(
            previewSettings: previewSettings,
            suggestionSettings: suggestionSettings);

        Assert.Same(hostManagement, services.Single(descriptor =>
            descriptor.ServiceType == typeof(IRagManagementService)).ImplementationInstance);
        Assert.Same(previewSettings, services.Single(descriptor =>
            descriptor.ServiceType == typeof(RagDocumentPreviewSettings)).ImplementationInstance);
        Assert.Same(suggestionSettings, services.Single(descriptor =>
            descriptor.ServiceType == typeof(RagMetadataSuggestionSettings)).ImplementationInstance);
    }

    [Fact]
    public void AddLariRetrievalRuntimeServices_WithHyDEOff_ResolvesNoQueryExpander()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IChatClientProvider>(new FixedChatClientProvider(new CountingChatClient()));

        services.AddLariRetrievalRuntimeServices();

        using var provider = services.BuildServiceProvider();
        Assert.Null(provider.GetService<IQueryExpander>());
    }

    [Fact]
    public void AddLariRetrievalRuntimeServices_WithHyDEOnAndAChatClient_ResolvesAQueryExpander()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IChatClientProvider>(new FixedChatClientProvider(new CountingChatClient()));

        services.AddLariRetrievalRuntimeServices(enableHyDE: true);

        using var provider = services.BuildServiceProvider();
        Assert.IsType<HydeQueryExpander>(provider.GetService<IQueryExpander>());
    }

    [Fact]
    public void AddLariRetrievalRuntimeServices_WithHyDEOnAndNoChatClient_ResolvesNoQueryExpander()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IChatClientProvider>(new FixedChatClientProvider(null));

        services.AddLariRetrievalRuntimeServices(enableHyDE: true);

        using var provider = services.BuildServiceProvider();
        Assert.Null(provider.GetService<IQueryExpander>());
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task Search_WithTheCollectionFlagOn_CallsTheChatModelOnlyWhenTheHostSwitchIsOn(bool hostSwitch, int expectedChatCalls)
    {
        var chat = new CountingChatClient();
        var services = new ServiceCollection();
        services.AddSingleton<IChatClientProvider>(new FixedChatClientProvider(chat));
        services.AddLariRetrievalRuntimeServices(enableHyDE: hostSwitch);
        using var provider = services.BuildServiceProvider();
        var catalog = new InMemoryRagCatalogStore();
        var now = DateTimeOffset.UtcNow;
        var collection = new RagCollectionRecord
        {
            Id = Guid.CreateVersion7(),
            TenantId = "tenant-a",
            Name = "Docs",
            Description = string.Empty,
            VectorStoreName = "lari-docs",
            EmbeddingDimensions = 2,
            IsEnabled = true,
            CreatedAt = now,
            UpdatedAt = now,
            HybridConfig = new HybridSearchConfig { HyDEEnabled = true, HyDECount = 1 }
        };
        await catalog.UpsertCollectionAsync(collection, cancellationToken: TestContext.Current.CancellationToken);
        var vectors = new TestVectorStore();
        var service = new DefaultRagManagementService(
            catalog,
            vectors,
            new DefaultRagService(vectors, new CapturingEmbeddingGenerator()),
            new MarkdownAwareChunker(),
            2,
            20,
            queryExpander: provider.GetService<IQueryExpander>());

        await service.SearchAsync(collection.Id, "tenant-a", "original", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(expectedChatCalls, chat.Calls);
    }

    private sealed class FixedChatClientProvider(IChatClient? client) : IChatClientProvider
    {
        public IChatClient? GetClient(string? name = null) => client;

        public IReadOnlyList<string> GetRegisteredClientNames() => [];
    }

    private sealed class CountingChatClient : IChatClient
    {
        public int Calls { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Answer 1: a hypothetical passage about the original question")));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? key = null) => null;

        public void Dispose() { }
    }
}

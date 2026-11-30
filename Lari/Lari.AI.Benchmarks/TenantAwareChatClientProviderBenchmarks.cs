using BenchmarkDotNet.Attributes;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Microsoft.Extensions.AI;

namespace Lari.AI.Benchmarks;

[MemoryDiagnoser]
public class TenantAwareChatClientProviderBenchmarks
{
    private TenantAwareChatClientProvider _provider = null!;
    private const string TenantId = "tenant-1";

    [GlobalSetup]
    public void Setup()
    {
        var inner = new DefaultChatClientProvider();
        var enablementStore = new InMemoryModuleEnablementStore();
        var factories = new List<IChatClientFactory> { new StubChatClientFactory() };

        enablementStore.UpsertAsync(
            new ModuleEnablementRecord(TenantId, "test-provider", true, DateTimeOffset.UtcNow, "test")).AsTask().Wait();

        var moduleRegistry = new InMemoryModuleRegistry(
            [new ModuleDescriptor("test-provider", ModuleCategory.ModelProvider, "Test")]);

        _provider = new TenantAwareChatClientProvider(
            inner, enablementStore, factories, moduleRegistry: moduleRegistry);
    }

    [Benchmark(Baseline = true)]
    public async Task<IChatClient?> GetClient_CacheHit()
        => await _provider.GetClientAsync("test-provider", TenantId);

    [Benchmark]
    public async Task<IChatClient?> GetClient_UnknownProvider_CacheMiss()
        => await _provider.GetClientAsync("nonexistent-provider", TenantId);

    private sealed class StubChatClientFactory : IChatClientFactory
    {
        public string ModuleName => "test-provider";
        public IChatClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config)
            => new StubChatClient();
    }

    private sealed class StubChatClient : IChatClient
    {
        public void Dispose() { }
        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
            await Task.Yield();
        }
    }
}

using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Runtime.Tests.Utilities.Domain;

/// <summary>The per-tenant client cache: keyed by the effective configuration, bounded, and disposing what it evicts.</summary>
public sealed class TenantAwareChatClientCacheTests
{
    private const string Tenant = "tenant-a";

    private static ModuleDescriptor Descriptor() => new("demo", ModuleCategory.ModelProvider, "Demo")
    {
        Parameters =
        [
            new ModuleParameterDefinition("ApiKey", "API key", null, true, true),
            new ModuleParameterDefinition("PromptCaching", "Prompt caching", null, false, false, "false") { Type = ModuleParameterType.Bool, AgentOverridable = true },
            new ModuleParameterDefinition("MaxOutputTokens", "Max output tokens", null, false, false, "4096") { Type = ModuleParameterType.Int, Min = 1, AgentOverridable = true, AgentOverrideCeiling = true },
        ]
    };

    private static async Task<(TenantAwareChatClientProvider Provider, CountingFactory Factory, InMemoryModuleConfigStore Store)> CreateAsync()
    {
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(new ModuleEnablementRecord(Tenant, "demo", true, DateTimeOffset.UtcNow, "test"), TestContext.Current.CancellationToken);
        var store = new InMemoryModuleConfigStore();
        await store.UpsertAsync(new ModuleConfigValue(Tenant, "demo", "ApiKey", "key-1", false, DateTimeOffset.UtcNow, "admin"), TestContext.Current.CancellationToken);
        var factory = new CountingFactory();
        var provider = new TenantAwareChatClientProvider(
            new DefaultChatClientProvider(), enablement, [factory], store, encryptionService: null,
            new InMemoryModuleRegistry([Descriptor()]), new ConfigurationBuilder().Build());
        return (provider, factory, store);
    }

    private static Dictionary<string, string> Options(params (string Key, string Value)[] pairs) => pairs.ToDictionary(p => p.Key, p => p.Value);

    [Fact]
    public async Task DifferentSpellingsOfTheSameEffectiveValueShareOneClient()
    {
        var (provider, factory, _) = await CreateAsync();
        var ct = TestContext.Current.CancellationToken;

        var a = await provider.GetClientAsync("demo", Tenant, Options(("PromptCaching", "True")), ct);
        var b = await provider.GetClientAsync("demo", Tenant, Options(("PromptCaching", "true")), ct);
        var c = await provider.GetClientAsync("demo", Tenant, Options(("promptcaching", "TRUE")), ct);
        var d = await provider.GetClientAsync("demo", Tenant, Options(("PromptCaching", "true"), ("NotAParameter", "x"), ("Junk", "1")), ct);

        Assert.Same(a, b);
        Assert.Same(a, c);
        Assert.Same(a, d);
        Assert.Equal(1, factory.Created);
    }

    [Fact]
    public async Task JunkKeysDoNotCreateClients_ButTheirIssuesAreStillReportedPerCall()
    {
        var (provider, factory, _) = await CreateAsync();
        var ct = TestContext.Current.CancellationToken;

        var plain = await provider.ResolveClientAsync("demo", Tenant, null, ct);
        var junk = await provider.ResolveClientAsync("demo", Tenant, Options(("Junk", "1")), ct);

        Assert.Same(plain.Client, junk.Client);
        Assert.Equal(1, factory.Created);
        Assert.NotEmpty(junk.IgnoredOptions!);
        Assert.Empty(plain.IgnoredOptions ?? []);
    }

    [Fact]
    public async Task ARotatedKeyReachesTheNextCall()
    {
        var (provider, factory, store) = await CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        var before = await provider.GetClientAsync("demo", Tenant, null, ct);

        await store.UpsertAsync(new ModuleConfigValue(Tenant, "demo", "ApiKey", "key-2", false, DateTimeOffset.UtcNow, "admin"), ct);
        var after = await provider.GetClientAsync("demo", Tenant, null, ct);

        Assert.NotSame(before, after);
        Assert.Equal("key-2", factory.Configs[^1]["ApiKey"]);
    }

    [Fact]
    public async Task AChangedCeilingReachesTheNextCall()
    {
        var (provider, factory, store) = await CreateAsync();
        var ct = TestContext.Current.CancellationToken;
        await store.UpsertAsync(new ModuleConfigValue(Tenant, "demo", "MaxOutputTokens", "1000", false, DateTimeOffset.UtcNow, "admin"), ct);
        var request = Options(("MaxOutputTokens", "5000"));
        var before = await provider.GetClientAsync("demo", Tenant, request, ct);
        Assert.Equal("1000", factory.Configs[^1]["MaxOutputTokens"]);

        await store.UpsertAsync(new ModuleConfigValue(Tenant, "demo", "MaxOutputTokens", "2000", false, DateTimeOffset.UtcNow, "admin"), ct);
        var after = await provider.GetClientAsync("demo", Tenant, request, ct);

        Assert.NotSame(before, after);
        Assert.Equal("2000", factory.Configs[^1]["MaxOutputTokens"]);
    }

    [Fact]
    public async Task TheCacheIsBoundedPerTenant_EvictsTheLeastRecentlyUsed_AndDisposesIt()
    {
        var cache = new TenantChatClientCache(capacityPerTenant: 3, retireGrace: TimeSpan.Zero);
        var clients = Enumerable.Range(0, 4).Select(_ => new DisposableClient()).ToArray();

        cache.GetOrAdd("t", "demo", "f0", clients[0]);
        cache.GetOrAdd("t", "demo", "f1", clients[1]);
        cache.GetOrAdd("t", "demo", "f2", clients[2]);
        Assert.Same(clients[0], cache.TryGet("t", "demo", "f0")); // f1 is now the least recently used
        cache.GetOrAdd("t", "demo", "f3", clients[3]);

        await cache.SettleAsync();
        Assert.Equal(3, cache.Count("t"));
        Assert.Null(cache.TryGet("t", "demo", "f1"));
        Assert.True(clients[1].Disposed);
        Assert.False(clients[0].Disposed || clients[2].Disposed || clients[3].Disposed);
    }

    [Fact]
    public void ATenantCannotEvictAnotherTenantsClients()
    {
        var cache = new TenantChatClientCache(capacityPerTenant: 1);
        var other = new DisposableClient();
        cache.GetOrAdd("other", "demo", "f", other);

        for (var i = 0; i < 5; i++)
        {
            cache.GetOrAdd("busy", "demo", "f" + i, new DisposableClient());
        }

        Assert.Same(other, cache.TryGet("other", "demo", "f"));
        Assert.False(other.Disposed);
        Assert.Equal(1, cache.Count("busy"));
    }

    [Fact]
    public async Task ALosingConcurrentCreationIsDisposedAndTheWinnerReturned()
    {
        var cache = new TenantChatClientCache(capacityPerTenant: 3);
        var winner = new DisposableClient();
        var loser = new DisposableClient();
        cache.GetOrAdd("t", "demo", "f", winner);

        var result = cache.GetOrAdd("t", "demo", "f", loser);

        await cache.SettleAsync();
        Assert.Same(winner, result);
        Assert.True(loser.Disposed);
        Assert.False(winner.Disposed);
    }

    [Fact]
    public void TheFingerprintIgnoresKeyCaseAndOrder_ButNotValues()
    {
        var one = TenantChatClientCache.Fingerprint(new Dictionary<string, string> { ["ApiKey"] = "k", ["PromptCaching"] = "true" });
        var two = TenantChatClientCache.Fingerprint(new Dictionary<string, string> { ["promptcaching"] = "true", ["APIKEY"] = "k" });
        var three = TenantChatClientCache.Fingerprint(new Dictionary<string, string> { ["ApiKey"] = "k2", ["PromptCaching"] = "true" });

        Assert.Equal(one, two);
        Assert.NotEqual(one, three);
        Assert.Equal(64, one.Length);
    }

    private sealed class DisposableClient : IChatClient
    {
        public bool Disposed { get; private set; }
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() => Disposed = true;
    }

    [Fact]
    public async Task RegisteredClientNames_ListTheModuleOfEveryFactoryNextToTheHostRegisteredClients()
    {
        var (provider, _, _) = await CreateAsync();
        var inner = new DefaultChatClientProvider();
        inner.RegisterClient("static-one", new DisposableClient());
        var withStatic = new TenantAwareChatClientProvider(
            inner, new InMemoryModuleEnablementStore(), [new CountingFactory()], new InMemoryModuleConfigStore(),
            encryptionService: null, new InMemoryModuleRegistry([Descriptor()]), new ConfigurationBuilder().Build());

        // The factory module is a name an agent (and a chat-model reranker) can resolve; the inner registry alone would list none of them.
        Assert.Equal(["demo"], provider.GetRegisteredClientNames());
        Assert.Equal(["demo", "static-one"], withStatic.GetRegisteredClientNames());
    }

    [Fact]
    public async Task RerankModelValidation_AcceptsTheModuleIdOfAFactoryAndRefusesAnUnknownName()
    {
        var (provider, _, _) = await CreateAsync();
        var named = new Lari.AI.Core.Retrieval.Domain.HybridSearchConfig
        {
            RerankerEnabled = true,
            RerankerKind = Lari.AI.Core.Retrieval.Domain.RerankerKind.ChatModel,
            RerankModelId = "demo"
        };

        Assert.Null(Lari.AI.Core.Retrieval.Domain.RerankModelValidation.Validate(named, provider));
        var refused = Lari.AI.Core.Retrieval.Domain.RerankModelValidation.Validate(named with { RerankModelId = "ghost" }, provider);
        Assert.Contains("Registered clients: demo.", refused);
    }

    private sealed class CountingFactory : IChatClientFactory
    {
        public string ModuleName => "demo";
        public int Created => Configs.Count;
        public List<IReadOnlyDictionary<string, string>> Configs { get; } = [];

        public IChatClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config)
        {
            Configs.Add(new Dictionary<string, string>(config, StringComparer.OrdinalIgnoreCase));
            return new DisposableClient();
        }
    }
}

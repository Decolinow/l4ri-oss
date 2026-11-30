using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Runtime.Tests.Utilities.Domain;

/// <summary>
/// The agent layer of the provider configuration: provider default &lt; tenant module configuration &lt; agent override.
/// </summary>
public sealed class TenantAwareChatClientProviderAgentOptionsTests
{
    private const string Tenant = "tenant-a";

    private static ModuleDescriptor Descriptor() => new("demo", ModuleCategory.ModelProvider, "Demo")
    {
        Parameters =
        [
            new ModuleParameterDefinition("ApiKey", "API key", null, true, true),
            new ModuleParameterDefinition("Model", "Model", null, false, false, "default-model") { Type = ModuleParameterType.String },
            new ModuleParameterDefinition("PromptCaching", "Prompt caching", null, false, false, "false") { Type = ModuleParameterType.Bool, AgentOverridable = true },
            new ModuleParameterDefinition("MaxOutputTokens", "Max output tokens", null, false, false, "4096") { Type = ModuleParameterType.Int, Min = 1, AgentOverridable = true, AgentOverrideCeiling = true },
            new ModuleParameterDefinition("Pinned", "Pinned", null, false, false) { Type = ModuleParameterType.Bool, AgentOverridable = true },
        ]
    };

    private static async Task<(TenantAwareChatClientProvider Provider, RecordingFactory Factory)> CreateAsync(
        IDictionary<string, string?>? hostConfig = null,
        params (string Name, string Value, bool Secret)[] tenantConfig)
    {
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(
            new ModuleEnablementRecord(Tenant, "demo", true, DateTimeOffset.UtcNow, "test"), TestContext.Current.CancellationToken);
        var store = new InMemoryModuleConfigStore();
        foreach (var (name, value, secret) in tenantConfig)
        {
            await store.UpsertAsync(
                new ModuleConfigValue(Tenant, "demo", name, value, secret, DateTimeOffset.UtcNow, "admin"), TestContext.Current.CancellationToken);
        }

        var factory = new RecordingFactory();
        var provider = new TenantAwareChatClientProvider(
            new DefaultChatClientProvider(),
            enablement,
            [factory],
            store,
            encryptionService: null,
            new InMemoryModuleRegistry([Descriptor()]),
            new ConfigurationBuilder().AddInMemoryCollection(hostConfig ?? new Dictionary<string, string?>()).Build());
        return (provider, factory);
    }

    private static Dictionary<string, string> Options(params (string Key, string Value)[] pairs)
        => pairs.ToDictionary(pair => pair.Key, pair => pair.Value);

    [Fact]
    public async Task AgentOverride_WinsOverTheTenantValueAndTheDeclaredDefault()
    {
        var (provider, factory) = await CreateAsync(null, ("PromptCaching", "false", false));

        await provider.GetClientAsync("demo", Tenant, Options(("PromptCaching", "true")), TestContext.Current.CancellationToken);

        Assert.Equal("true", factory.Configs.Single()["PromptCaching"]);
        Assert.Equal("default-model", factory.Configs.Single()["Model"]);
    }

    [Fact]
    public async Task WithoutAgentOptions_TheTenantValueStaysInForce()
    {
        var (provider, factory) = await CreateAsync(null, ("PromptCaching", "true", false));

        await provider.GetClientAsync("demo", Tenant, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("true", factory.Configs.Single()["PromptCaching"]);
    }

    [Fact]
    public async Task TwoAgentsWithDifferentOptions_NeverShareAClient()
    {
        var (provider, factory) = await CreateAsync();

        var plain = await provider.GetClientAsync("demo", Tenant, cancellationToken: TestContext.Current.CancellationToken);
        var cachingAgent = await provider.GetClientAsync("demo", Tenant, Options(("PromptCaching", "true")), TestContext.Current.CancellationToken);
        var otherAgent = await provider.GetClientAsync("demo", Tenant, Options(("PromptCaching", "false")), TestContext.Current.CancellationToken);
        var cachingAgentAgain = await provider.GetClientAsync("demo", Tenant, Options(("PromptCaching", "true")), TestContext.Current.CancellationToken);

        Assert.NotSame(plain, cachingAgent);
        Assert.NotSame(cachingAgent, otherAgent);
        Assert.Same(cachingAgent, cachingAgentAgain);
        // The cache is keyed by the effective configuration: an agent that asks for the value the module already has shares its client.
        Assert.Same(plain, otherAgent);
        Assert.Equal(2, factory.Configs.Count);
        Assert.False(bool.Parse(factory.Configs[0]["PromptCaching"]));
        Assert.True(bool.Parse(factory.Configs[1]["PromptCaching"]));
    }

    [Fact]
    public async Task AnAgentWithoutOptions_KeepsTheClientAnEmptyOptionSetUsed()
    {
        var (provider, factory) = await CreateAsync();

        var first = await provider.GetClientAsync("demo", Tenant, cancellationToken: TestContext.Current.CancellationToken);
        var second = await provider.GetClientAsync("demo", Tenant, new Dictionary<string, string>(), TestContext.Current.CancellationToken);
        var third = await provider.GetClientAsync("demo", Tenant, Options(("PromptCaching", " ")), TestContext.Current.CancellationToken);

        Assert.Same(first, second);
        Assert.Same(first, third);
        Assert.Single(factory.Configs);
    }

    [Fact]
    public async Task ASecretOrUnknownOrHostPinnedOption_IsIgnoredWithAWarningAndTheRunStillGetsAClient()
    {
        var (provider, factory) = await CreateAsync(
            new Dictionary<string, string?> { ["Modules:demo:Pinned"] = "false" },
            ("ApiKey", "tenant-key", false));
        var requested = Options(("ApiKey", "stolen"), ("Gone", "1"), ("Pinned", "true"), ("PromptCaching", "true"));

        var resolution = await provider.ResolveClientAsync("demo", Tenant, requested, TestContext.Current.CancellationToken);

        Assert.NotNull(resolution.Client);
        var config = factory.Configs.Single();
        Assert.Equal("tenant-key", config["ApiKey"]);
        Assert.False(config.ContainsKey("Gone"));
        Assert.Equal("false", config["Pinned"]);
        Assert.Equal("true", config["PromptCaching"]);
        Assert.Equal(["PromptCaching"], resolution.AppliedOptions!.Keys.ToArray());
        Assert.Equal(
            ["ApiKey", "Gone", "Pinned"],
            resolution.IgnoredOptions!.Select(issue => issue.Key).Order().ToArray());

        // A cached client reports the same details on every run, not only the first.
        var again = await provider.ResolveClientAsync("demo", Tenant, requested, TestContext.Current.CancellationToken);
        Assert.Same(resolution.Client, again.Client);
        Assert.Equal(3, again.IgnoredOptions!.Count);
        Assert.Single(factory.Configs);
    }

    [Fact]
    public async Task WithoutAnOperatorValue_TheDeclaredDefaultIsNotALimit()
    {
        var (provider, factory) = await CreateAsync();

        await provider.GetClientAsync("demo", Tenant, Options(("MaxOutputTokens", "9000")), TestContext.Current.CancellationToken);

        Assert.Equal("9000", factory.Configs.Single()["MaxOutputTokens"]);
    }

    [Fact]
    public async Task AHostPinnedValueIsALimitToo()
    {
        var (provider, factory) = await CreateAsync(new Dictionary<string, string?> { ["Modules:demo:MaxOutputTokens"] = "1000" });

        // The host pins the parameter, so no agent value applies at all.
        var resolution = await provider.ResolveClientAsync("demo", Tenant, Options(("MaxOutputTokens", "500")), TestContext.Current.CancellationToken);

        Assert.Equal("1000", factory.Configs.Single()["MaxOutputTokens"]);
        Assert.Equal(AgentProviderOptionIssueKind.HostPinned, Assert.Single(resolution.IgnoredOptions!).Kind);
    }

    [Fact]
    public async Task AnOverrideCannotRaiseAnOperatorLimit_ButCanLowerIt()
    {
        var (provider, factory) = await CreateAsync(null, ("MaxOutputTokens", "2000", false));

        await provider.GetClientAsync("demo", Tenant, Options(("MaxOutputTokens", "9000")), TestContext.Current.CancellationToken);
        await provider.GetClientAsync("demo", Tenant, Options(("MaxOutputTokens", "500")), TestContext.Current.CancellationToken);

        Assert.Equal("2000", factory.Configs[0]["MaxOutputTokens"]);
        Assert.Equal("500", factory.Configs[1]["MaxOutputTokens"]);
    }

    [Fact]
    public async Task AnInvalidStoredValue_IsDroppedAtRunTimeInsteadOfFailingTheRun()
    {
        var (provider, factory) = await CreateAsync();

        await provider.GetClientAsync("demo", Tenant, Options(("PromptCaching", "perhaps")), TestContext.Current.CancellationToken);

        Assert.Equal("false", factory.Configs.Single()["PromptCaching"]);
    }

    [Fact]
    public async Task EndToEnd_AgentAWithAnOverrideAndAgentBWithout_GetDifferentEffectiveOptions()
    {
        var (provider, factory) = await CreateAsync(null, ("PromptCaching", "false", false), ("MaxOutputTokens", "4000", false));
        var agentA = Options(("PromptCaching", "true"), ("MaxOutputTokens", "1500"));

        var clientA = (FakeChatClient)(await provider.GetClientAsync("demo", Tenant, agentA, TestContext.Current.CancellationToken))!;
        var clientB = (FakeChatClient)(await provider.GetClientAsync("demo", Tenant, null, TestContext.Current.CancellationToken))!;

        Assert.NotSame(clientA, clientB);
        Assert.Equal("true", clientA.Config["PromptCaching"]);
        Assert.Equal("1500", clientA.Config["MaxOutputTokens"]);
        Assert.Equal("false", clientB.Config["PromptCaching"]);
        Assert.Equal("4000", clientB.Config["MaxOutputTokens"]);
        Assert.Equal(2, factory.Configs.Count);
    }

    [Fact]
    public async Task WithNoModuleConfiguration_OptionsAloneDoNotBuildAFactoryClient()
    {
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(
            new ModuleEnablementRecord(Tenant, "demo", true, DateTimeOffset.UtcNow, "test"), TestContext.Current.CancellationToken);
        var inner = new DefaultChatClientProvider();
        var registered = new FakeChatClient(new Dictionary<string, string>());
        inner.RegisterClient("demo", registered);
        var factory = new RecordingFactory();
        var provider = new TenantAwareChatClientProvider(
            inner,
            enablement,
            [factory],
            new InMemoryModuleConfigStore(),
            null,
            new InMemoryModuleRegistry([new ModuleDescriptor("demo", ModuleCategory.ModelProvider, "Demo")]),
            new ConfigurationBuilder().Build());

        var client = await provider.GetClientAsync("demo", Tenant, Options(("PromptCaching", "true")), TestContext.Current.CancellationToken);

        Assert.Same(registered, client);
        Assert.Empty(factory.Configs);
    }

    private sealed class FakeChatClient(IReadOnlyDictionary<string, string> config) : IChatClient
    {
        public IReadOnlyDictionary<string, string> Config { get; } = config;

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

    private sealed class RecordingFactory : IChatClientFactory
    {
        public string ModuleName => "demo";
        public List<IReadOnlyDictionary<string, string>> Configs { get; } = [];

        public IChatClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config)
        {
            Configs.Add(new Dictionary<string, string>(config, StringComparer.OrdinalIgnoreCase));
            return new FakeChatClient(Configs[^1]);
        }
    }
}

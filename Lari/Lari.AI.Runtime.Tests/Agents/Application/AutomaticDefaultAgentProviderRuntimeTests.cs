using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Application;

/// <summary>The DefaultAgent that pins no provider resolves one per run; a pinned agent and every other agent are untouched.</summary>
public sealed class AutomaticDefaultAgentProviderRuntimeTests
{
    [Fact]
    public async Task AnAutomaticDefaultAgent_RunsOnTheResolvedProviderAndModelAndSaysSo()
    {
        var agent = DefaultAgentDefinitionFactory.Create();
        var (events, provider, run) = await RunAsync(
            agent, new FixedResolver(new("openrouter", "OpenRouter", "google/gemini-3.5-flash-lite", [new("openrouter", true, "usable")])));

        Assert.Equal("openrouter", provider.Name);
        Assert.Equal("openrouter", run!.ResolvedChatClientName);
        Assert.Equal("google/gemini-3.5-flash-lite", run.ResolvedModelId);
        var trace = Assert.Single(events, evt => evt.Message.StartsWith("Automatic provider", StringComparison.Ordinal));
        Assert.Equal("Automatic provider: OpenRouter · google/gemini-3.5-flash-lite.", trace.Message);
        Assert.Contains("automatic_provider", JsonSerializer.Serialize(trace.Data), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAutomaticDefaultAgent_WithNoUsableProvider_FailsWithTheTypedNotConfiguredError()
    {
        var (events, provider, run) = await RunAsync(DefaultAgentDefinitionFactory.Create(), new FixedResolver(null));

        var failure = Assert.Single(events, evt => evt.Type == AgentRunEventType.RunFailed);
        Assert.Equal("No model provider is configured: add a key in Admin > Modules.", failure.Message);
        Assert.Contains("provider_not_configured", JsonSerializer.Serialize(failure.Data), StringComparison.Ordinal);
        Assert.Null(provider.Name);
        Assert.Equal(AgentRunState.Failed, run!.State);
    }

    [Fact]
    public async Task APinnedDefaultAgent_IsNotResolved()
    {
        var agent = DefaultAgentDefinitionFactory.Create(DefaultAgentOptions.CreateCore("anthropic", "claude-x"));
        var resolver = new FixedResolver(new("openrouter", "OpenRouter", "m", []));

        var (_, provider, run) = await RunAsync(agent, resolver);

        Assert.Equal(0, resolver.Calls);
        Assert.Equal("anthropic", provider.Name);
        Assert.Equal("claude-x", run!.ResolvedModelId);
    }

    [Fact]
    public async Task AnAgentBoundToAProvider_IsUnaffected()
    {
        var agent = AgentDefinitions.CreateDefault("Support", "Desc", chatClientName: "zai", modelId: "glm");
        var resolver = new FixedResolver(new("openrouter", "OpenRouter", "m", []));

        var (_, provider, _) = await RunAsync(agent, resolver);

        Assert.Equal(0, resolver.Calls);
        Assert.Equal("zai", provider.Name);
    }

    [Fact]
    public async Task ACallerOverrideAndTheDeterministicMode_SkipTheResolution()
    {
        var resolver = new FixedResolver(new("openrouter", "OpenRouter", "m", []));

        var (_, overridden, _) = await RunAsync(DefaultAgentDefinitionFactory.Create(), resolver, request => request with { ChatClientNameOverride = "anthropic" });
        var (_, deterministic, _) = await RunAsync(
            DefaultAgentDefinitionFactory.Create(), resolver, request => request with { ExecutionMode = AgentRunExecutionMode.Deterministic });

        Assert.Equal(0, resolver.Calls);
        Assert.Equal("anthropic", overridden.Name);
        Assert.True(string.IsNullOrEmpty(deterministic.Name));
    }

    [Fact]
    public async Task WithoutAResolver_TheDefaultAgentKeepsItsOwnProvider()
    {
        var (_, provider, _) = await RunAsync(DefaultAgentDefinitionFactory.Create(), resolver: null);

        Assert.True(string.IsNullOrEmpty(provider.Name));
    }

    [Fact]
    public async Task AModuleAgentWithNoProviderCalledDirectly_RunsOnThePinnedDefaultAgentPair()
    {
        var resolver = new FixedResolver(new("openrouter", "OpenRouter", "m", []));

        var (_, provider, run) = await RunAsync(
            ModuleAgent(), resolver, also: DefaultAgentDefinitionFactory.Create(DefaultAgentOptions.CreateCore("anthropic", "claude-x")));

        Assert.Equal(0, resolver.Calls);
        Assert.Equal("anthropic", provider.Name);
        Assert.Equal("anthropic", run!.ResolvedChatClientName);
        Assert.Equal("claude-x", run.ResolvedModelId);
    }

    [Fact]
    public async Task AModuleAgentWithNoProviderCalledDirectly_RunsOnTheResolvedProviderWhenTheDefaultAgentPinsNone()
    {
        var resolver = new FixedResolver(new("openrouter", "OpenRouter", "m", []));

        var (_, provider, run) = await RunAsync(ModuleAgent(), resolver, also: DefaultAgentDefinitionFactory.Create());

        Assert.Equal("openrouter", provider.Name);
        Assert.Equal("m", run!.ResolvedModelId);
    }

    [Fact]
    public async Task AModuleAgentWithNoUsableProvider_IsLeftAsItIs()
    {
        var (events, provider, _) = await RunAsync(ModuleAgent(), new FixedResolver(null));

        Assert.True(string.IsNullOrEmpty(provider.Name));
        Assert.DoesNotContain(events, evt => evt.Message.StartsWith("No model provider is configured", StringComparison.Ordinal));
    }

    private static AgentDefinition ModuleAgent()
        => AgentDefinitions.CreateDefault("Stage", "Desc") with { Kind = AgentKind.Module, OwnerModule = "stages" };

    private static async Task<(List<AgentRunEvent> Events, RecordingProvider Provider, AgentRun? Run)> RunAsync(
        AgentDefinition agent,
        IDefaultAgentProviderResolver? resolver,
        Func<AgentRunRequest, AgentRunRequest>? configure = null,
        AgentDefinition? also = null)
    {
        var registry = new InMemoryAgentRegistry();
        registry.Register(agent);
        if (also is not null) registry.Register(also);
        var provider = new RecordingProvider();
        var runStore = new Lari.AI.Runtime.Runs.Infrastructure.InMemory.InMemoryRunStore();
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: provider,
            runStore: runStore,
            defaultAgentProviderResolver: resolver);
        var runId = Guid.NewGuid();
        var request = new AgentRunRequest(agent.Id, "hello") { TenantId = "tenant-1", UserId = "user-1", RunId = runId };
        request = configure?.Invoke(request) ?? request;

        var events = await runtime.RunAsync(request, cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(cancellationToken: TestContext.Current.CancellationToken);
        var run = await runStore.GetAsync(new AgentRunId(runId), "tenant-1", TestContext.Current.CancellationToken);
        return (events, provider, run);
    }

    private sealed class FixedResolver(DefaultAgentProviderResolution? resolution) : IDefaultAgentProviderResolver
    {
        public int Calls { get; private set; }

        public ValueTask<DefaultAgentProviderResolution?> ResolveAsync(string tenantId, CancellationToken cancellationToken = default)
        {
            Calls++;
            return ValueTask.FromResult(resolution);
        }

        public ValueTask<IReadOnlyList<DefaultAgentProviderCandidate>> ExplainAsync(string tenantId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<DefaultAgentProviderCandidate>>([]);
    }

    private sealed class RecordingProvider : IChatClientProvider
    {
        public string? Name { get; private set; }

        public IChatClient? GetClient(string? name = null) => null;

        public IReadOnlyList<string> GetRegisteredClientNames() => [];

        public ValueTask<IChatClient?> GetClientAsync(
            string? name,
            string? tenantId,
            IReadOnlyDictionary<string, string>? agentOptions,
            CancellationToken cancellationToken = default)
        {
            Name = name;
            return new ValueTask<IChatClient?>((IChatClient?)null);
        }
    }
}

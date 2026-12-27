using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Application;

/// <summary>A run resolves its chat client with the agent's provider settings, and only for the provider they belong to.</summary>
public sealed class AgentProviderOptionsRuntimeTests
{
    private static readonly Dictionary<string, string> Settings = new() { ["PromptCaching"] = "true" };

    [Fact]
    public async Task TheRunPassesTheAgentsOptionsToTheProvider()
    {
        var provider = await RunAsync("demo", Settings);

        Assert.Equal("demo", provider.Name);
        Assert.Equal("true", provider.Options!["PromptCaching"]);
    }

    [Fact]
    public async Task AnAgentWithoutOptionsPassesNone()
    {
        var provider = await RunAsync("demo", null);

        Assert.True(provider.Options is null or { Count: 0 });
    }

    [Fact]
    public async Task ACallerThatSelectsAnotherProvider_DoesNotApplyTheOptionsOfTheStoredOne()
    {
        var provider = await RunAsync("demo", Settings, providerOverride: "other");

        Assert.Equal("other", provider.Name);
        Assert.True(provider.Options is null or { Count: 0 });
    }

    [Fact]
    public async Task ACallerThatNamesTheSameProvider_KeepsTheOptions()
    {
        var provider = await RunAsync("demo", Settings, providerOverride: "DEMO", modelOverride: "other-model");

        Assert.Equal("true", provider.Options!["PromptCaching"]);
    }

    [Fact]
    public async Task ModelScopedOptionsApplyOnlyToTheirModelAndOverrideTheProviderWideOnes()
    {
        var scoped = new Dictionary<string, string>
        {
            ["PromptCaching"] = "false",
            ["CacheTtl"] = "5m",
            [AgentProviderOptions.ScopedKey("PromptCaching", "m1")] = "true",
            [AgentProviderOptions.ScopedKey("CacheTtl", "other-model")] = "1h"
        };

        var onStoredModel = await RunAsync("demo", scoped);
        var onOtherModel = await RunAsync("demo", scoped, modelOverride: "other-model");
        var onUnlistedModel = await RunAsync("demo", scoped, modelOverride: "third");

        Assert.Equal("true", onStoredModel.Options!["PromptCaching"]);
        Assert.Equal("5m", onStoredModel.Options["CacheTtl"]);
        Assert.Equal("false", onOtherModel.Options!["PromptCaching"]);
        Assert.Equal("1h", onOtherModel.Options["CacheTtl"]);
        Assert.Equal("false", onUnlistedModel.Options!["PromptCaching"]);
        Assert.DoesNotContain(onStoredModel.Options.Keys, key => key.Contains(AgentProviderOptions.ModelScopeSeparator));
    }

    private static async Task<RecordingProvider> RunAsync(
        string chatClientName,
        IReadOnlyDictionary<string, string>? options,
        string? providerOverride = null,
        string? modelOverride = null)
    {
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("Tuned", "Desc", "Be brief.", chatClientName: chatClientName, modelId: "m1") with
        {
            ProviderOptions = options
        };
        registry.Register(agent);
        var provider = new RecordingProvider();
        var runtime = new InMemoryAgentRuntime(agentRegistry: registry, chatClientProvider: provider);
        var request = new AgentRunRequest(agent.Id, "hi")
        {
            TenantId = "tenant-1",
            UserId = "user-1",
            ChatClientNameOverride = providerOverride,
            ModelIdOverride = modelOverride
        };

        await runtime.RunAsync(request, cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(cancellationToken: TestContext.Current.CancellationToken);
        return provider;
    }

    private sealed class RecordingProvider : IChatClientProvider
    {
        public string? Name { get; private set; }
        public IReadOnlyDictionary<string, string>? Options { get; private set; }

        public IChatClient? GetClient(string? name = null) => null;

        public IReadOnlyList<string> GetRegisteredClientNames() => [];

        public ValueTask<IChatClient?> GetClientAsync(
            string? name,
            string? tenantId,
            IReadOnlyDictionary<string, string>? agentOptions,
            CancellationToken cancellationToken = default)
        {
            Name = name;
            Options = agentOptions;
            return new ValueTask<IChatClient?>((IChatClient?)null);
        }
    }
}

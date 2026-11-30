using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Application;

/// <summary>
/// Two agents of one provider, one with a provider setting and one without, run through the real runtime and the real
/// tenant-aware provider with a fake client factory: each run gets its own effective options and its trace shows them.
/// </summary>
public sealed class AgentProviderOptionsEndToEndTests
{
    private const string Tenant = "tenant-1";

    private static readonly ModuleDescriptor Descriptor = new("demo", ModuleCategory.ModelProvider, "Demo")
    {
        Parameters =
        [
            new ModuleParameterDefinition("ApiKey", "API key", null, true, true),
            new ModuleParameterDefinition("Model", "Model", null, false, false, "m") { Type = ModuleParameterType.String },
            new ModuleParameterDefinition("PromptCaching", "Prompt caching", null, false, false, "false") { Type = ModuleParameterType.Bool, AgentOverridable = true },
        ]
    };

    [Fact]
    public async Task AgentAWithAnOverrideAndAgentBWithoutIt_RunWithDifferentEffectiveOptions_AndTheTraceShowsThem()
    {
        var enablement = new InMemoryModuleEnablementStore();
        await enablement.UpsertAsync(
            new ModuleEnablementRecord(Tenant, "demo", true, DateTimeOffset.UtcNow, "test"), TestContext.Current.CancellationToken);
        var configStore = new InMemoryModuleConfigStore();
        await configStore.UpsertAsync(
            new ModuleConfigValue(Tenant, "demo", "ApiKey", "tenant-key", false, DateTimeOffset.UtcNow, "admin"), TestContext.Current.CancellationToken);
        var factory = new FakeFactory();
        var provider = new TenantAwareChatClientProvider(
            new DefaultChatClientProvider(),
            enablement,
            [factory],
            configStore,
            null,
            new InMemoryModuleRegistry([Descriptor]),
            new ConfigurationBuilder().Build());

        var registry = new InMemoryAgentRegistry();
        // The activity listener below sees the AgentRun spans of every test running in this process at the same time, so the
        // agents get names no other test uses and the collected spans live in a thread-safe queue that is read as a snapshot.
        var nameA = "A-" + Guid.NewGuid().ToString("N");
        var nameB = "B-" + Guid.NewGuid().ToString("N");
        var agentA = AgentDefinitions.CreateDefault(nameA, "tuned", "Be brief.", chatClientName: "demo", modelId: "m1") with
        {
            ProviderOptions = new Dictionary<string, string> { ["PromptCaching"] = "true", ["Gone"] = "1" }
        };
        var agentB = AgentDefinitions.CreateDefault(nameB, "plain", "Be brief.", chatClientName: "demo", modelId: "m1");
        registry.Register(agentA);
        registry.Register(agentB);
        var runtime = new InMemoryAgentRuntime(agentRegistry: registry, chatClientProvider: provider);

        var collected = new ConcurrentQueue<(string Agent, string? Options, string[] Ignored)>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == LariDiagnostics.ServiceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.OperationName == "AgentRun")
                {
                    collected.Enqueue((
                        (string)activity.GetTagItem("lari.agent.name")!,
                        activity.GetTagItem("lari.provider.options") as string,
                        activity.Events.Where(evt => evt.Name == "lari.provider.option.ignored").Select(evt => evt.Tags.First(tag => tag.Key == "option").Value!.ToString()!).ToArray()));
                }
            }
        };
        ActivitySource.AddActivityListener(listener);

        var eventsA = await RunAsync(runtime, agentA);
        var eventsB = await RunAsync(runtime, agentB);

        Assert.Equal(2, factory.Clients.Count);
        Assert.Equal("true", factory.Clients[0].Config["PromptCaching"]);
        Assert.Equal("false", factory.Clients[1].Config["PromptCaching"]);
        Assert.Equal("tenant-key", factory.Clients[0].Config["ApiKey"]);

        var optionsEvent = Assert.Single(eventsA, evt => evt.Type == AgentRunEventType.ModelRequestStarted && evt.Message.StartsWith("Provider settings", StringComparison.Ordinal));
        Assert.Equal("Provider settings for this agent: PromptCaching=true.", optionsEvent.Message);
        using var data = JsonDocument.Parse(JsonSerializer.Serialize(optionsEvent.Data));
        Assert.Equal("true", data.RootElement.GetProperty("providerOptions").GetProperty("PromptCaching").GetString());
        Assert.Equal("Gone", Assert.Single(data.RootElement.GetProperty("ignored").EnumerateArray()).GetProperty("option").GetString());
        Assert.DoesNotContain(eventsB, evt => evt.Message.StartsWith("Provider settings", StringComparison.Ordinal));

        var tags = collected.ToArray();
        Assert.Contains(tags, tag => tag.Agent == nameA && tag.Options == "PromptCaching=true" && tag.Ignored.SequenceEqual(new[] { "Gone" }));
        Assert.Contains(tags, tag => tag.Agent == nameB && tag.Options is null && tag.Ignored.Length == 0);
    }

    private static Task<List<AgentRunEvent>> RunAsync(InMemoryAgentRuntime runtime, AgentDefinition agent)
        => runtime.RunAsync(
                new AgentRunRequest(agent.Id, "hi") { TenantId = Tenant, UserId = "user-1" },
                cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(cancellationToken: TestContext.Current.CancellationToken).AsTask();

    private sealed class FakeFactory : IChatClientFactory
    {
        public string ModuleName => "demo";
        public List<FakeClient> Clients { get; } = [];

        public IChatClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config)
        {
            var client = new FakeClient(new Dictionary<string, string>(config, StringComparer.OrdinalIgnoreCase));
            Clients.Add(client);
            return client;
        }
    }

    private sealed class FakeClient(IReadOnlyDictionary<string, string> config) : IChatClient
    {
        public IReadOnlyDictionary<string, string> Config { get; } = config;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate { ModelId = "m1", Contents = { new TextContent("ok") } };
        }

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("demo", new Uri("https://example.invalid"), "m1") : null;

        public void Dispose()
        {
        }
    }
}

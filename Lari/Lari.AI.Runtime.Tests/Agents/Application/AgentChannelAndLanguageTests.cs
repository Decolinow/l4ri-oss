using System.Runtime.CompilerServices;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Application;

/// <summary>An agent refuses only the channels it was turned off for, and answers a conversation in its language.</summary>
public sealed class AgentChannelAndLanguageTests
{
    [Fact]
    public void OnlyAnExplicitlyDisabledChannelIsRefused()
    {
        var agent = AgentDefinitions.CreateDefault("Writer", "Desc", "Write.");

        Assert.All(AgentChannels.All, channel => Assert.True(AgentChannels.Serves(agent, channel)));
        var closed = agent with { DisabledChannels = [AgentChannels.Alexa] };
        Assert.False(AgentChannels.Serves(closed, AgentChannels.Alexa));
        Assert.True(AgentChannels.Serves(closed, AgentChannels.Web));
        Assert.True(AgentChannels.Serves(closed, null));
    }

    [Fact]
    public async Task ARunFromADisabledChannelNeverReachesTheModel()
    {
        var agent = AgentDefinitions.CreateDefault("Writer", "Desc", "Write.") with { DisabledChannels = [AgentChannels.WhatsApp] };
        var (runtime, model) = Build(agent);

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await runtime.RunAsync(
                new AgentRunRequest(agent.Id, "Oi") { TenantId = "tenant-1", UserId = "user-1", Channel = AgentChannels.WhatsApp },
                cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(cancellationToken: TestContext.Current.CancellationToken));

        Assert.Empty(model.SystemTexts);
    }

    [Theory]
    [InlineData(null, "português do Brasil")]
    [InlineData("en-US", "Answer in English")]
    public async Task AConversationIsToldTheAgentsLanguage(string? language, string expected)
    {
        var agent = AgentDefinitions.CreateDefault("Writer", "Desc", "Write.") with { ReplyLanguage = language ?? "pt-BR" };
        var (runtime, model) = Build(agent);

        await runtime.RunAsync(
                new AgentRunRequest(agent.Id, "Oi") { TenantId = "tenant-1", UserId = "user-1", SessionId = Guid.NewGuid().ToString() },
                cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains(expected, Assert.Single(model.SystemTexts), StringComparison.Ordinal);
    }

    private static (InMemoryAgentRuntime Runtime, RecordingModel Model) Build(AgentDefinition agent)
    {
        var registry = new InMemoryAgentRegistry();
        registry.Register(agent);
        var model = new RecordingModel();
        return (new InMemoryAgentRuntime(agentRegistry: registry, chatClientProvider: new DefaultChatClientProvider(model)), model);
    }

    private sealed class RecordingModel : IChatClient
    {
        public List<string> SystemTexts { get; } = [];

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            SystemTexts.Add(string.Join('\n', messages.Where(m => m.Role == ChatRole.System).Select(m => m.Text)) + options?.Instructions);
            await Task.Yield();
            yield return new ChatResponseUpdate { Contents = { new TextContent("Pronto.") } };
        }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}

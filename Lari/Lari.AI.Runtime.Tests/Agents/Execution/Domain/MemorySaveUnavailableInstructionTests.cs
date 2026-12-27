using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Identity.Authorization;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Lari.AI.Core.Tools.Ports;
using Microsoft.Extensions.AI;
using Moq;
using System.ComponentModel;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>A user whose profile cannot save memories is told why, instead of a vague answer.</summary>
public sealed class MemorySaveUnavailableInstructionTests
{
    private const string TenantId = "tenant-a";
    private const string UserId = "user-a";

    private sealed class MemorySave
    {
        [Description("Saves a memory.")]
        [LariTool("save_memory", RequiredPermissions = [LariPermissions.ToolsExecute])]
        public string Save() => "saved";
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task TheModelIsToldOnlyWhenSavingIsWithheld(bool permitted, bool told)
    {
        var token = TestContext.Current.CancellationToken;
        var agent = AgentDefinitions.CreateDefault("chat", "You help.") with
        {
            TenantId = TenantId,
            Tools = [new ToolDescriptor("save_memory", "declared", [])]
        };
        var registry = new InMemoryToolRegistry();
        var memory = new MemorySave();
        await registry.RegisterAsync(memory.GetType(), memory, cancellationToken: token);
        var access = new Lari.AI.Runtime.Tests.Shared.AccessFixture();
        await access.SeedAsync(TenantId, UserId, permissions: permitted ? [LariPermissions.ToolsExecute] : [], cancellationToken: token);
        var sent = new List<ChatMessage>();
        var client = new Mock<IChatClient>();
        client.Setup(candidate => candidate.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<ChatMessage> messages, ChatOptions _, CancellationToken _) =>
            {
                sent.AddRange(messages);
                return Answer();
            });
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: new InMemoryAgentRegistry([agent]), runStore: new InMemoryRunStore(), toolRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(client.Object),
            authorizationService: new DefaultAuthorizationService(access.Resolver),
            contextOptions: new RuntimeContextOptions { ToolExposureMode = ToolExposureMode.PermittedOnly });

        await foreach (var _ in runtime.RunAsync(new AgentRunRequest(agent.Id, "remember this") { TenantId = TenantId, UserId = UserId }, token))
        {
        }

        Assert.Equal(told, sent.Any(message => message.Role == ChatRole.System
            && message.Text.Contains(InMemoryAgentRuntime.MemorySaveUnavailableInstruction, StringComparison.Ordinal)));
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Answer()
    {
        await Task.Yield();
        yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
    }
}

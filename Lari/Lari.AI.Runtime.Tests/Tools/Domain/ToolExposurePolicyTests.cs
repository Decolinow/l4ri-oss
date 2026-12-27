using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Identity.Authorization;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Moq;
using System.ComponentModel;
using Xunit;

namespace Lari.AI.Runtime.Tests.Tools.Domain;

public sealed class ToolExposurePolicyTests
{
    [Fact]
    public async Task PermittedOnly_InjectsOnlyToolsTheRequestingUserCanExecute()
    {
        var access = new Lari.AI.Runtime.Tests.Shared.AccessFixture();
        await access.SeedAsync("tenant-a", "user-a", permissions: ["test.secure"], cancellationToken: TestContext.Current.CancellationToken);
        var registry = new InMemoryToolRegistry();
        await registry.RegisterAsync(new SecureTool(), cancellationToken: TestContext.Current.CancellationToken);
        var tool = (await registry.ListAsync(ToolQuery.All, cancellationToken: TestContext.Current.CancellationToken)).Single();
        var agent = AgentDefinitions.CreateDefault("secure-agent", "Uses a secure tool", tools: [tool]) with
        {
            TenantId = "tenant-a"
        };
        var registryOfAgents = new InMemoryAgentRegistry([agent]);
        ChatOptions? options = null;
        var client = ChatClientReturningText("Done.", captured => options = captured);
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registryOfAgents,
            toolRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(client.Object),
            authorizationService: new DefaultAuthorizationService(access.Resolver),
            contextOptions: new RuntimeContextOptions
            {
                ToolExposureMode = ToolExposureMode.PermittedOnly
            });

        await runtime.RunAsync(new AgentRunRequest(agent.Id, "Start")
        {
            TenantId = "tenant-a",
            UserId = "user-a"
        }, TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains(options!.Tools!.OfType<AIFunction>(), candidate => candidate.Name == "secure_tool");
    }

    [Fact]
    public async Task PermittedOnly_HidesToolWhenTheRequestingUserLacksPermission()
    {
        var registry = new InMemoryToolRegistry();
        await registry.RegisterAsync(new SecureTool(), cancellationToken: TestContext.Current.CancellationToken);
        var tool = (await registry.ListAsync(ToolQuery.All, cancellationToken: TestContext.Current.CancellationToken)).Single();
        var agent = AgentDefinitions.CreateDefault("secure-agent", "Uses a secure tool", tools: [tool]) with
        {
            TenantId = "tenant-a"
        };
        var registryOfAgents = new InMemoryAgentRegistry([agent]);
        ChatOptions? options = null;
        var client = ChatClientReturningText("Done.", captured => options = captured);
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registryOfAgents,
            toolRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(client.Object),
            authorizationService: new DefaultAuthorizationService(new Lari.AI.Runtime.Tests.Shared.AccessFixture().Resolver),
            contextOptions: new RuntimeContextOptions
            {
                ToolExposureMode = ToolExposureMode.PermittedOnly
            });

        await runtime.RunAsync(new AgentRunRequest(agent.Id, "Start")
        {
            TenantId = "tenant-a",
            UserId = "user-without-permission"
        }, TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.DoesNotContain(options!.Tools?.OfType<AIFunction>() ?? [], candidate => candidate.Name == "secure_tool");
    }

    // The server setting, or the agent's own mode over a server that shows everything.
    [Theory]
    [InlineData(ToolExposureMode.Deferred, null)]
    [InlineData(ToolExposureMode.Always, ToolExposureMode.Deferred)]
    [InlineData(ToolExposureMode.Always, ToolExposureMode.PermittedOnly)]
    public async Task ToolSearch_NeitherDeclaresNorWithholdsAToolTheUserCannotExecute(ToolExposureMode server, ToolExposureMode? own)
    {
        var registry = new InMemoryToolRegistry();
        await registry.RegisterAsync(new SecureTool(), cancellationToken: TestContext.Current.CancellationToken);
        var secure = (await registry.ListAsync(ToolQuery.All, cancellationToken: TestContext.Current.CancellationToken)).Single();
        var open = new ToolDescriptor("open_tool", "Open to everyone.", []) { FromMcpServer = true };
        var agent = AgentDefinitions.CreateDefault("secure-agent", "Uses a secure tool", tools: [secure with { FromMcpServer = true }, open]) with
        {
            TenantId = "tenant-a",
            ToolExposureMode = own
        };
        ChatOptions? options = null;
        var client = ChatClientReturningText("Done.", captured => options = captured);
        var access = new Lari.AI.Runtime.Tests.Shared.AccessFixture();
        await access.SeedAsync("tenant-a", "user-a", permissions: [LariPermissions.ToolsExecute], cancellationToken: TestContext.Current.CancellationToken);
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: new InMemoryAgentRegistry([agent]),
            toolRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(client.Object),
            authorizationService: new DefaultAuthorizationService(access.Resolver),
            contextOptions: new RuntimeContextOptions { ToolExposureMode = server, DeferredToolsMinimum = 1 });

        await runtime.RunAsync(new AgentRunRequest(agent.Id, "Start")
        {
            TenantId = "tenant-a",
            UserId = "user-a"
        }, TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        // The search only reaches what is in the request, so a tool that is not there cannot be found.
        var names = options!.Tools!.OfType<AIFunction>().Select(function => function.Name).ToList();
        Assert.Contains("open_tool", names);
        Assert.DoesNotContain("secure_tool", names);
    }

    [Fact]
    public async Task Always_InjectsToolMetadataEvenWhenInvocationWouldBeDenied()
    {
        var registry = new InMemoryToolRegistry();
        await registry.RegisterAsync(new SecureTool(), cancellationToken: TestContext.Current.CancellationToken);
        var tool = (await registry.ListAsync(ToolQuery.All, cancellationToken: TestContext.Current.CancellationToken)).Single();
        var agent = AgentDefinitions.CreateDefault("secure-agent", "Uses a secure tool", tools: [tool]);
        var registryOfAgents = new InMemoryAgentRegistry([agent]);
        ChatOptions? options = null;
        var client = ChatClientReturningText("Done.", captured => options = captured);
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registryOfAgents,
            toolRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(client.Object),
            authorizationService: new DefaultAuthorizationService(new Lari.AI.Runtime.Tests.Shared.AccessFixture().Resolver),
            contextOptions: new RuntimeContextOptions
            {
                ToolExposureMode = ToolExposureMode.Always
            });

        await runtime.RunAsync(new AgentRunRequest(agent.Id, "Start")
        {
            TenantId = "default",
            UserId = "user-without-permission"
        }, TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains(options!.Tools!.OfType<AIFunction>(), candidate => candidate.Name == "secure_tool");
    }


    private static Mock<IChatClient> ChatClientReturningText(
        string text,
        Action<ChatOptions> capture)
    {
        var client = new Mock<IChatClient>();
        client.Setup(candidate => candidate.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<ChatMessage>, ChatOptions, CancellationToken>((_, options, _) => capture(options))
            .Returns(ToAsyncEnumerable(new ChatResponse(new ChatMessage(ChatRole.Assistant, text))));
        return client;
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> ToAsyncEnumerable(ChatResponse response)
    {
        var message = response.Messages.FirstOrDefault();
        if (message != null)
        {
            yield return new ChatResponseUpdate
            {
                Role = message.Role,
                Contents = message.Contents,
                FinishReason = response.FinishReason
            };
        }

        await Task.Yield();
    }

    private sealed class SecureTool
    {
        [Description("Uses a permission protected operation.")]
        [LariTool("secure_tool", RequiredPermissions = ["test.secure"])]
        public string Execute() => "secure result";
    }
}

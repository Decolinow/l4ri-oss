using Lari.AI.Runtime.Security;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Identity.Authorization;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Tests.Shared;
using Lari.AI.Runtime.Tools.BuiltIn;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Tools.Domain;

/// <summary>Which built-in tools that read the host or reach outside each built-in profile is offered and may run.</summary>
public sealed class BuiltInHostToolPermissionTests
{
    private static readonly string[] HostTools =
    [
        "read_file", "grep_search", "find_in_file", "get_file_info", "list_directory", "fetch_url_content",
        "get_system_information", "get_environment_variable"
    ];

    [Theory]
    [InlineData(BuiltInAccessProfiles.ViewerId, false)]
    [InlineData(BuiltInAccessProfiles.DeveloperId, true)]
    [InlineData(BuiltInAccessProfiles.OperatorId, true)]
    [InlineData(BuiltInAccessProfiles.AdministratorId, true)]
    public async Task HostTools_AreOfferedAndAuthorizedOnlyWithTheToolPermission(string profileId, bool allowed)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var profile = BuiltInAccessProfiles.All.Single(candidate => candidate.Id == profileId);
        var access = new AccessFixture();
        await access.SeedAsync("tenant-a", "user-a", permissions: [.. profile.Permissions], cancellationToken: cancellationToken);
        var registry = new InMemoryToolRegistry();
        await registry.RegisterAsync(new FileSystemTools(Path.GetTempPath()), cancellationToken: cancellationToken);
        await registry.RegisterAsync(new NetworkTools(OutboundHttpClients.FromUnguarded(new HttpClient())), cancellationToken: cancellationToken);
        await registry.RegisterAsync(new SystemTools(), cancellationToken: cancellationToken);
        var descriptors = (await registry.ListAsync(ToolQuery.All, cancellationToken: cancellationToken)).ToList();
        var authorization = new DefaultAuthorizationService(access.Resolver);
        var agent = AgentDefinitions.CreateDefault("helper", "Helps.", tools: descriptors) with { TenantId = "tenant-a" };
        var offered = new List<string>();
        var client = new Mock<IChatClient>();
        client
            .Setup(chat => chat.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions?>(), It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<ChatMessage> _, ChatOptions? options, CancellationToken _) =>
            {
                offered.AddRange(options?.Tools?.Select(tool => tool.Name) ?? []);
                return new[] { new ChatResponseUpdate(ChatRole.Assistant, "Done.") }.ToAsyncEnumerable();
            });
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: new InMemoryAgentRegistry([agent]),
            toolRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(client.Object),
            authorizationService: authorization,
            contextOptions: new RuntimeContextOptions { ToolExposureMode = ToolExposureMode.PermittedOnly });

        await runtime.RunAsync(new AgentRunRequest(agent.Id, "Start") { TenantId = "tenant-a", UserId = "user-a" }, cancellationToken)
            .ToListAsync(cancellationToken);

        Assert.Contains("generate_guid", offered);
        foreach (var name in HostTools)
        {
            var descriptor = descriptors.Single(candidate => candidate.Name == name);
            var decision = await authorization.AuthorizeToolAsync(
                descriptor,
                new ToolInvocationContext("call-1", name, "{}", Lari.AI.Core.Runs.Domain.AgentRunId.Create(), "tenant-a") { UserId = "user-a" },
                cancellationToken);
            Assert.True(allowed == decision.IsAllowed, $"{name} authorization");
            Assert.True(allowed == offered.Contains(name), $"{name} offered");
        }
    }

    [Fact]
    public async Task MemoryTools_AreAllowedToAViewer_WhoCanOnlyChat()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var access = new AccessFixture();
        await access.SeedAsync("tenant-a", "user-a", permissions: [.. BuiltInAccessProfiles.Viewer.Permissions], cancellationToken: cancellationToken);
        var registry = new InMemoryToolRegistry();
        await registry.RegisterAsync(new MemoryTools(Mock.Of<IMemoryService>()), cancellationToken: cancellationToken);
        var authorization = new DefaultAuthorizationService(access.Resolver);

        var descriptors = (await registry.ListAsync(ToolQuery.All, cancellationToken: cancellationToken)).ToList();

        Assert.Equal(4, descriptors.Count);
        foreach (var descriptor in descriptors)
        {
            var decision = await authorization.AuthorizeToolAsync(
                descriptor,
                new ToolInvocationContext("call-1", descriptor.Name, "{}", Lari.AI.Core.Runs.Domain.AgentRunId.Create(), "tenant-a") { UserId = "user-a" },
                cancellationToken);
            Assert.True(decision.IsAllowed, descriptor.Name);
        }
    }
}

using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Tools.BuiltIn;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using System.Runtime.CompilerServices;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

public sealed class ProblemReportOfferTests
{
    private sealed class Recorder : IChatClient
    {
        public string[] Offered = [];

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            Offered = options?.Tools?.Select(tool => tool.Name).ToArray() ?? [];
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    public async Task ReportProblem_IsOfferedOnlyWithTheOptInInAnUnattendedRun(bool optIn, bool someoneCanAnswer, bool offered)
    {
        var ct = TestContext.Current.CancellationToken;
        var tools = new InMemoryToolRegistry();
        await tools.RegisterAsync(new ProblemReportTools(new InMemoryProblemReportStore(), new InMemoryRunStore()), cancellationToken: ct);
        var descriptors = await tools.ListAsync(ToolQuery.All, ct);
        // Listing the tool is not enough: only the flag offers it.
        var agent = AgentDefinitions.CreateDefault("Reader", "Reads.", "You read.", tools: [.. descriptors]) with { AllowProblemReports = optIn };
        var client = new Recorder();
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: new InMemoryAgentRegistry([agent]),
            chatClientProvider: new DefaultChatClientProvider(client),
            toolRegistry: tools,
            toolInvoker: new Lari.AI.Runtime.Tools.Reflection.ReflectionToolInvoker(tools));

        await runtime.RunAsync(new AgentRunRequest(agent.Id, "go") { TenantId = string.Empty, AllowsUserQuestions = someoneCanAnswer }, ct).ToListAsync(ct);

        Assert.Equal(offered, client.Offered.Contains(ProblemReportTools.ToolName));
    }
}

using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Plans.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Microsoft.Extensions.AI;

namespace Lari.AI.Runtime.Tests.Plans.Planning;

/// <summary>Fakes shared by the planning and verification tests: a model with scripted answers and one usable agent.</summary>
internal static class PlanTestKit
{
    public static readonly Guid Writer = new("11111111-1111-1111-1111-111111111111");

    public static InMemoryAgentRegistry Agents() => new(
    [
        new AgentDefinition
        {
            Id = new AgentId(Writer), VersionId = AgentVersionId.Create(), Name = "Writer", Description = "Writes texts.", TenantId = "t1"
        }
    ]);

    public static string Task(string id, string dependsOn = "", decimal estimate = 0.5m) => $$"""
        {"id":"{{id}}","title":"Task {{id}}","instructions":"Write it.","dependsOn":[{{dependsOn}}],
         "assignee":{"kind":"agent","agentId":"{{Writer}}","role":""},
         "doneWhen":[{"kind":"artifact","description":"A file","criteria":[],"toolName":"","argumentsJson":"","jsonPath":"",
           "expectation":"exists","expectedValue":"","artifactKind":"file","minCount":1,"role":""}],
         "exclusiveResource":"","model":"","estimatedUsd":{{estimate.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}
        """;

    public static string Plan(params string[] tasks) => $$"""{"title":"Plan","tasks":[{{string.Join(',', tasks)}}],"outcome":[]}""";

    public sealed class Access : IAgentAccessPolicy
    {
        public ValueTask<bool> CanRunAsync(AgentDefinition agent, string tenantId, string userId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(true);
    }

    public sealed class Model(params string[] answers) : IChatClient, IChatClientProvider
    {
        private readonly Queue<string> _answers = new(answers);

        public List<(IReadOnlyList<ChatMessage> Messages, ChatOptions? Options)> Calls { get; } = [];

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Calls.Add((messages.ToList(), options));
            return System.Threading.Tasks.Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, _answers.Dequeue())));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }

        public IChatClient? GetClient(string? name = null) => this;

        public IReadOnlyList<string> GetRegisteredClientNames() => ["default"];
    }
}

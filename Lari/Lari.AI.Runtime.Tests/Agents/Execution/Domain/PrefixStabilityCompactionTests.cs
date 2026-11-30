using System.Text;
using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>
/// A compaction rewrites the request prefix, and a signed thinking block is bound to the prefix it was produced for.
/// These tests drive the real runtime through a scripted tool loop with large tool results (so a proactive compaction
/// happens in the middle of the run) and a model that signs reasoning in every assistant turn, and compare what the model
/// client receives in each round: the system text never changes, the signed payloads from before the compaction are not
/// sent again, and the rounds after the compaction only append.
/// </summary>
public sealed class PrefixStabilityCompactionTests
{
    private const int Rounds = 14;

    [Fact]
    public async Task PrefixStability_ProactiveCompactionInRoundThree_KeepsSystemIdenticalAndClearsStaleThinking()
    {
        var rounds = await RunAsync();

        Assert.Equal(Rounds, rounds.Count);
        var compactedAt = FirstCompactedRound(rounds);
        Assert.True(compactedAt > 0, "The scenario must exercise a proactive compaction.");
        Assert.All(rounds, round => Assert.Equal(rounds[0].System, round.System));

        for (var index = compactedAt - 1; index < rounds.Count; index++)
        {
            // Signature n is produced by the response of round n, so every signature in a request sent at or after the
            // compaction must come from a response given after it (round compactedAt or later).
            foreach (var signature in rounds[index].Signatures)
            {
                Assert.True(
                    signature >= compactedAt,
                    $"Round {index + 1} sent signature {signature} issued before the compaction in round {compactedAt}.");
            }
        }

        // The round that compacts sends no signed block at all, the next ones send only the new ones.
        Assert.Empty(rounds[compactedAt - 1].Signatures);
        if (compactedAt < rounds.Count)
        {
            Assert.Contains(compactedAt, rounds[compactedAt].Signatures);
        }
    }

    [Fact]
    public async Task PrefixStability_AfterCompaction_NextRoundsAreAppendOnly()
    {
        var rounds = await RunAsync();
        var compactedAt = FirstCompactedRound(rounds);
        Assert.True(compactedAt > 0 && compactedAt + 2 <= rounds.Count, "The scenario must compact early enough to observe two later rounds.");

        // Hysteresis: the pass compacts to the target, not to the trigger, so the rounds after it append without a second pass.
        for (var index = compactedAt; index < compactedAt + 2; index++)
        {
            var previous = rounds[index - 1];
            var current = rounds[index];
            Assert.True(current.Messages.Count > previous.Messages.Count, $"Round {index + 1} must add messages.");
            Assert.Equal(previous.Messages, current.Messages.Take(previous.Messages.Count).ToList());
            Assert.Equal(1, current.Summaries);
        }
    }

    private static int FirstCompactedRound(IReadOnlyList<Round> rounds)
    {
        for (var index = 0; index < rounds.Count; index++)
        {
            if (rounds[index].Summaries > 0)
            {
                return index + 1;
            }
        }

        return 0;
    }

    private sealed record Round(string System, IReadOnlyList<string> Messages, IReadOnlyList<int> Signatures, int Summaries);

    private static async Task<List<Round>> RunAsync()
    {
        var agent = AgentDefinitions.CreateDefault("Looper", "Runs a lookup loop.", "You are a lookup agent.") with
        {
            Tools = [new ToolDescriptor("Lookup", "Looks a value up.", [])]
        };
        var registry = new InMemoryAgentRegistry();
        registry.Register(agent);

        var rounds = new List<Round>();
        var chatClient = new Mock<IChatClient>();
        chatClient
            .Setup(client => client.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<ChatMessage> messages, ChatOptions? _, CancellationToken _) =>
            {
                // The runtime mutates its list after the call, so the request is captured now.
                var list = messages.ToList();
                var signatures = list
                    .SelectMany(message => message.Contents.OfType<TextReasoningContent>())
                    .Where(reasoning => !string.IsNullOrEmpty(reasoning.ProtectedData))
                    .Select(reasoning => int.Parse(reasoning.ProtectedData!["sig-".Length..]))
                    .ToList();
                rounds.Add(new Round(
                    string.Join("\n", list.Where(message => message.Role == ChatRole.System).Select(message => message.Text)),
                    list.Where(message => message.Role != ChatRole.System).Select(Serialize).ToList(),
                    signatures,
                    list.Count(ContextBudgetManager.IsSummary)));
                var round = rounds.Count;
                return round < Rounds ? ToolCallStream(round) : TextStream("Done.");
            });

        var toolInvoker = new Mock<IToolInvoker>();
        toolInvoker
            .Setup(invoker => invoker.InvokeAsync(It.IsAny<ToolInvocationContext>(), It.IsAny<CancellationToken>()))
            .Returns((ToolInvocationContext context, CancellationToken _) =>
                ValueTask.FromResult(new ToolInvocationResult(context.ToolUseId, $"Result {context.ToolUseId}: {new string('r', 600)}")));

        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(chatClient.Object),
            toolInvoker: toolInvoker.Object,
            runStore: new InMemoryRunStore(),
            runtimeLimits: RuntimeLimits.Default with { MaxIterations = Rounds + 5, MaxToolCalls = Rounds + 5 },
            contextOptions: new RuntimeContextOptions { MaxInputTokens = 2_000, ReservedOutputTokens = 500 });

        await runtime.RunAsync(new AgentRunRequest(agent.Id, "Look up the values.") { TenantId = string.Empty }, TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);
        return rounds;
    }

    private static string Serialize(ChatMessage message)
    {
        var text = new StringBuilder(message.Role.Value).Append('|');
        foreach (var content in message.Contents)
        {
            text.Append(content switch
            {
                TextContent t => "text:" + t.Text,
                TextReasoningContent r => $"reasoning:{r.Text}:{r.ProtectedData}",
                FunctionCallContent c => $"call:{c.CallId}:{c.Name}:{JsonSerializer.Serialize(c.Arguments)}",
                FunctionResultContent r => $"result:{r.CallId}:{(r.Result is string s ? s : JsonSerializer.Serialize(r.Result))}",
                _ => content.GetType().Name
            }).Append('\u001f');
        }

        return text.ToString();
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> ToolCallStream(int round)
    {
        yield return new ChatResponseUpdate
        {
            Contents =
            {
                new TextReasoningContent("thinking " + round) { ProtectedData = "sig-" + round },
                new FunctionCallContent("lookup-" + round, "Lookup", new Dictionary<string, object?> { ["key"] = round })
            }
        };
        await Task.Yield();
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> TextStream(string text)
    {
        yield return new ChatResponseUpdate { Contents = { new TextContent(text) } };
        await Task.Yield();
    }
}

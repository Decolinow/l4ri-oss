using Lari.AI.Core.Conversations.Domain;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Faults;

public sealed class HistoryShapeTests
{
    [Fact]
    public async Task RunAsync_WithThirteenStoredToolTurns_SendsAValidConversation()
    {
        var token = TestContext.Current.CancellationToken;
        var harness = new FaultHarness([ScriptedTurn.Text("fine")], withSession: true);
        await harness.ChatStore.UpsertAsync(
            new ChatSession(harness.SessionId, string.Empty, DateTimeOffset.UtcNow), cancellationToken: token);
        var at = DateTimeOffset.UtcNow.AddHours(-1);
        for (var turn = 0; turn < 13; turn++)
        {
            var id = $"call-{turn}";
            await AddAsync(harness, ChatRole.User, new TextContent($"question {turn}"), at = at.AddSeconds(1));
            await AddAsync(harness, ChatRole.Assistant, new FunctionCallContent(id, "SafeTool"), at = at.AddSeconds(1));
            await AddAsync(harness, ChatRole.Tool, new FunctionResultContent(id, "ok"), at = at.AddSeconds(1));
            await AddAsync(harness, ChatRole.Assistant, new TextContent($"answer {turn}"), at = at.AddSeconds(1));
        }

        await harness.RunToEndAsync(token);

        Assert.Null(harness.Failure);
        var request = harness.Client.Requests[0];
        var conversation = request.Where(m => m.Role != ChatRole.System).ToList();
        Assert.Equal(ChatRole.User, conversation[0].Role);
        var seenCalls = new HashSet<string>();
        foreach (var message in request)
        {
            foreach (var call in message.Contents.OfType<FunctionCallContent>())
            {
                seenCalls.Add(call.CallId);
            }

            foreach (var result in message.Contents.OfType<FunctionResultContent>())
            {
                Assert.Contains(result.CallId, seenCalls);
            }
        }

        var answered = request.SelectMany(m => m.Contents.OfType<FunctionResultContent>()).Select(r => r.CallId).ToHashSet();
        Assert.All(seenCalls, id => Assert.Contains(id, answered));
    }

    private static async Task AddAsync(FaultHarness harness, ChatRole role, AIContent content, DateTimeOffset at)
        => await harness.ChatStore.AddAsync(
            new ChatMessageRecord(Guid.NewGuid(), harness.SessionId, role, at)
            {
                TenantId = string.Empty,
                AIContents = [content]
            },
            cancellationToken: TestContext.Current.CancellationToken);
}

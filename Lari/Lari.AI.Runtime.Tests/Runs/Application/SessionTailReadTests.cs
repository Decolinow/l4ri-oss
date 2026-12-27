using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Runs.Application;

public sealed class SessionTailReadTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheNewestEventsOfASession_AreTheTailInChronologicalOrder()
    {
        var store = new InMemoryAgentRunEventStore();
        var runId = new AgentRunId(Guid.NewGuid());
        var start = DateTimeOffset.UtcNow;
        for (var index = 1; index <= 10; index++)
        {
            await store.AppendAsync(new AgentRunEvent(AgentRunEventType.OutputDeltaProduced, $"e{index}", start.AddSeconds(index))
            {
                RunId = runId,
                RootRunId = runId,
                Sequence = index,
                SessionId = "session-1"
            }, Ct);
        }

        var tail = await store.GetBySessionNewestAsync("session-1", 3, Ct);

        Assert.Equal(["e8", "e9", "e10"], tail.Select(evt => evt.Message));
        Assert.Equal(10, (await store.GetBySessionNewestAsync("session-1", 50, Ct)).Count);
    }

    [Fact]
    public async Task TheMessagesBeforeACursor_AreTheNewestOnesOlderThanIt()
    {
        var store = new InMemoryChatStore();
        var sessionId = Guid.NewGuid();
        for (var index = 1; index <= 6; index++)
        {
            await store.AddAsync(new ChatMessageRecord(Guid.NewGuid(), sessionId, ChatRole.User, DateTimeOffset.UtcNow.AddSeconds(index))
            {
                TenantId = "t",
                Content = $"m{index}"
            }, Ct);
        }

        var all = await store.GetHistoryAsync(sessionId, "t", 10, Ct);
        var cursor = all[4].Sequence;
        var page = await store.GetBeforeAsync(sessionId, "t", cursor, 2, Ct);

        Assert.Equal(["m3", "m4"], page.Select(message => message.Content));
        Assert.Empty(await store.GetBeforeAsync(sessionId, "other", cursor, 2, Ct));
    }
}

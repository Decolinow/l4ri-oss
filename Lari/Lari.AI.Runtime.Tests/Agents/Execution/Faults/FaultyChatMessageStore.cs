using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Faults;

internal sealed class FaultyChatMessageStore(IChatMessageStore inner, FaultPlan plan) : IChatMessageStore
{
    public ValueTask<IReadOnlyList<ChatMessageRecord>> GetHistoryAsync(Guid sessionId, string tenantId, int limit = 50, CancellationToken cancellationToken = default)
    {
        plan.Check(nameof(GetHistoryAsync), cancellationToken);
        return inner.GetHistoryAsync(sessionId, tenantId, limit, cancellationToken);
    }

    public ValueTask AddAsync(ChatMessageRecord message, CancellationToken cancellationToken = default)
    {
        plan.Check(nameof(AddAsync), cancellationToken);
        return inner.AddAsync(message, cancellationToken);
    }
}

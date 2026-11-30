using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Faults;

internal sealed class FaultyRunEventBus(IRunEventBus inner, FaultPlan plan) : IRunEventBus
{
    public ValueTask PublishAsync(AgentRunEvent runEvent, CancellationToken cancellationToken = default)
    {
        plan.Check(nameof(PublishAsync), cancellationToken);
        return inner.PublishAsync(runEvent, cancellationToken);
    }

    // Subscribing is how a test reads the stream back, so it is never made to fail.
    public IAsyncEnumerable<AgentRunEvent> SubscribeAsync(
        AgentRunId runId,
        long? afterSequence = null,
        CancellationToken cancellationToken = default)
        => inner.SubscribeAsync(runId, afterSequence, cancellationToken);

    public ValueTask<long> GetLastSequenceAsync(AgentRunId runId, CancellationToken cancellationToken = default)
    {
        plan.Check(nameof(GetLastSequenceAsync), cancellationToken);
        return inner.GetLastSequenceAsync(runId, cancellationToken);
    }
}

using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Runs.Orchestration;

/// <summary>
/// Polls an <see cref="IRunCancellationStore"/> for the duration of a run and
/// cancels the owner token source (<c>ownerCts</c>) the moment a cancellation request is
/// observed. Shared by every <see cref="IAgentRunOrchestrator"/>
/// implementation because the client's <c>POST .../cancel</c> can land on any
/// API instance, not necessarily the one actually processing the run — the
/// durable store is what carries the signal across that gap.
/// </summary>
internal static class RunCancellationWatcher
{
    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(2);

    public static async Task WatchAsync(
        IRunCancellationStore cancellationStore,
        AgentRunId runId,
        CancellationTokenSource ownerCts,
        CancellationToken shutdownToken,
        TimeSpan? pollInterval = null,
        ILogger? logger = null)
    {
        try
        {
            while (!shutdownToken.IsCancellationRequested)
            {
                await Task.Delay(pollInterval ?? DefaultPollInterval, shutdownToken);
                try
                {
                    if (await cancellationStore.IsCancellationRequestedAsync(runId, shutdownToken))
                    {
                        ownerCts.Cancel();
                        return;
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    // A transient store failure must not end the watch: a cancellation request
                    // is durable, so the next poll can still observe it.
                    logger?.LogWarning(
                        exception,
                        "Cancellation check failed for run {RunId}; retrying on the next poll.",
                        runId);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}

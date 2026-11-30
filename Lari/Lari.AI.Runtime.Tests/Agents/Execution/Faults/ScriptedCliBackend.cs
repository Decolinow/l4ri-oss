using Lari.AI.Core.Agents.Domain;
using Lari.AI.Runtime.Agents.Execution;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Faults;

/// <summary>
/// An external-agent backend that streams one chunk of text and then ends as told: with an error, or after
/// cancelling a source and throwing a cancellation, as a killed process would.
/// </summary>
internal sealed class ScriptedCliBackend(Exception? error = null, CancellationTokenSource? cancelSource = null) : IAgentExecutionBackend
{
    public string ExecutionKind => AgentExecutionKinds.Codex;

    public async IAsyncEnumerable<string> ExecuteAsync(
        AgentExecutionContext context,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.Yield();
        yield return "partial";
        await Task.Yield();

        if (cancelSource is not null)
        {
            await cancelSource.CancelAsync();
            throw new OperationCanceledException(cancelSource.Token);
        }

        if (error is not null)
        {
            throw error;
        }
    }
}

using Lari.AI.Core.Observability.Domain;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Observability.Application;

/// <summary>
/// A logging scope that follows a run: every log line written while a step of the run executes carries <c>run_id</c>,
/// <c>session_id</c>, <c>user_hash</c> and <c>agent_id</c> (a value that does not exist is left out). The raw user id is never in the
/// scope: the hash is keyed (<see cref="UserHash"/>) and absent when no key is configured.
/// </summary>
/// <remarks>
/// An async iterator loses ambient context at every <c>yield</c> (the next step runs in the caller's context), so the scope is
/// entered again for each step, the same technique as <c>LariDiagnostics.WithCurrentActivity</c>. The keys are already snake case,
/// so they pass the naming policy of the log sinks unchanged. A child run opens its own scope inside the parent's: the innermost
/// value of a key wins, and the child carries the session of the run it descends from.
/// </remarks>
public static class RunLogScope
{
    /// <summary>Log field with the run id.</summary>
    public const string RunIdKey = "run_id";
    /// <summary>Log field with the chat session id.</summary>
    public const string SessionIdKey = "session_id";
    /// <summary>Log field with the hash of the user id (see <see cref="UserHash"/>).</summary>
    public const string UserHashKey = "user_hash";
    /// <summary>Log field with the agent id.</summary>
    public const string AgentIdKey = "agent_id";

    /// <summary>Builds the scope state; values that are null or blank are omitted.</summary>
    public static IReadOnlyDictionary<string, object> CreateState(
        Guid runId,
        string? sessionId,
        string? tenantId,
        string? userId,
        Guid? agentId)
    {
        var state = new Dictionary<string, object>(4, StringComparer.Ordinal)
        {
            [RunIdKey] = runId.ToString(),
        };

        if (!string.IsNullOrWhiteSpace(sessionId)) state[SessionIdKey] = sessionId;
        if (UserHash.Compute(tenantId, userId) is { } userHash) state[UserHashKey] = userHash;
        if (agentId is { } agent && agent != Guid.Empty) state[AgentIdKey] = agent.ToString();
        return state;
    }

    /// <summary>Runs every step of <paramref name="source"/> inside the scope. A <c>null</c> logger returns the source unchanged.</summary>
    public static IAsyncEnumerable<T> Wrap<T>(ILogger? logger, IReadOnlyDictionary<string, object> state, IAsyncEnumerable<T> source)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(source);
        return logger is null ? source : WrapCore(logger, state, source);
    }

    private static async IAsyncEnumerable<T> WrapCore<T>(ILogger logger, IReadOnlyDictionary<string, object> state, IAsyncEnumerable<T> source)
    {
        await using var enumerator = source.GetAsyncEnumerator(CancellationToken.None);
        while (true)
        {
            bool hasNext;
            using (logger.BeginScope(state))
            {
                hasNext = await enumerator.MoveNextAsync();
            }

            if (!hasNext)
            {
                yield break;
            }

            yield return enumerator.Current;
        }
    }
}

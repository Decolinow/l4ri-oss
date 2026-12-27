using System.Collections.Concurrent;
using System.Text;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Runs.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Lari.AI.Channels.Alexa;

internal sealed record AlexaVoiceRun(
    string SessionId, Task<string> Answer, CancellationTokenSource Cancellation, DateTimeOffset StartedAt, AgentRunRequest Request);

/// <summary>
/// The voice runs that have not been answered yet, at most one per speaker. A run outlives the request that started
/// it, so a later turn can deliver its answer. Held in memory.
/// </summary>
internal sealed class AlexaVoiceRuns(
    IOptions<AlexaOptions> options,
    ILogger<AlexaVoiceRuns> logger,
    IAgentRuntime? agentRuntime = null,
    TimeProvider? timeProvider = null) : IDisposable
{
    private const int MaxPending = 32;
    private const string Failed = "Não consegui fazer isso agora.";
    private static readonly TimeSpan Kept = TimeSpan.FromMinutes(10);

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, AlexaVoiceRun> _pending = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    public AlexaVoiceRun? Find(string speakerKey)
    {
        RemoveOld();
        return _pending.GetValueOrDefault(speakerKey);
    }

    /// <summary>Null when the speaker already has a run working, too many are pending or there is no runtime.</summary>
    public AlexaVoiceRun? TryStart(string speakerKey, string sessionId, AgentRunRequest request)
    {
        RemoveOld();
        lock (_gate)
        {
            var existing = _pending.GetValueOrDefault(speakerKey);
            if (agentRuntime is null
                || existing is { Answer.IsCompleted: false }
                || (existing is null && _pending.Count >= MaxPending))
            {
                return null;
            }

            // Not the request's token: the run goes on after the deadline of the request.
            var cancellation = new CancellationTokenSource(options.Value.RunTimeout);
            var token = cancellation.Token;
            var answer = Task.Run(() => RunAsync(agentRuntime, request, token), CancellationToken.None);
            return _pending[speakerKey] = new AlexaVoiceRun(sessionId, answer, cancellation, _clock.GetUtcNow(), request);
        }
    }

    public void Delivered(string speakerKey, AlexaVoiceRun run)
        => _pending.TryRemove(new KeyValuePair<string, AlexaVoiceRun>(speakerKey, run));

    public void Cancel(string speakerKey, string? sessionId = null)
    {
        if (_pending.TryGetValue(speakerKey, out var run) && (sessionId is null || run.SessionId == sessionId))
        {
            run.Cancellation.Cancel();
            Delivered(speakerKey, run);
        }
    }

    public void Dispose()
    {
        foreach (var run in _pending.Values)
        {
            run.Cancellation.Cancel();
        }
    }

    private void RemoveOld()
    {
        var limit = _clock.GetUtcNow() - Kept;
        foreach (var entry in _pending)
        {
            if (entry.Value.StartedAt < limit)
            {
                entry.Value.Cancellation.Cancel();
                _pending.TryRemove(entry);
            }
        }
    }

    private async Task<string> RunAsync(IAgentRuntime runtime, AgentRunRequest request, CancellationToken cancellationToken)
    {
        var runId = new AgentRunId(request.RunId!.Value);
        var output = new StringBuilder();
        var failed = false;
        var paused = false;
        using var timing = AlexaMetrics.Time("agent_run");
        try
        {
            await foreach (var agentEvent in runtime.RunAsync(request, cancellationToken))
            {
                switch (agentEvent.Type)
                {
                    case AgentRunEventType.OutputDeltaProduced when agentEvent.RunId == runId:
                        output.Append(agentEvent.Message);
                        break;
                    case AgentRunEventType.ApprovalRequested:
                        paused = true;
                        break;
                    case AgentRunEventType.RunFailed:
                    case AgentRunEventType.RunCancelled:
                    case AgentRunEventType.BudgetExceeded:
                    case AgentRunEventType.ContextLimitExceeded:
                        failed = true;
                        break;
                }
            }
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "An Alexa voice run failed: {RunId}.", runId.Value);
            return Failed;
        }

        if (paused)
        {
            return "Isso precisa da sua aprovação no console. Por voz eu não aprovo.";
        }

        var text = output.ToString().Trim();
        return failed || text.Length == 0 ? Failed : text;
    }
}

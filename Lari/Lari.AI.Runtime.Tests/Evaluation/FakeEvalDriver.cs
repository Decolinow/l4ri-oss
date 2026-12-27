using System.Text.Json;
using Lari.AI.Core.Evaluation.Domain;
using Lari.AI.Core.Evaluation.Ports;
using Lari.AI.Runtime.Evaluation.Application;

namespace Lari.AI.Runtime.Tests.Evaluation;

internal static class Ev
{
    public static EvalEvent Make(string type, string run, string? agent = null, long seq = 0, object? data = null, string? source = null)
        => new(type, run, source, agent, seq, data is null ? default : JsonSerializer.SerializeToElement(data));
}

/// <summary>A driver that plays back scripted events, one script per started run.</summary>
internal sealed class FakeEvalDriver : IEvalRunDriver
{
    private int _next;
    public List<Func<string, IReadOnlyList<EvalEvent>>> Scripts { get; } = [];
    public Dictionary<string, IReadOnlyList<EvalEvent>> Runs { get; } = [];
    public List<string> Started { get; } = [];
    public List<string> Answered { get; } = [];
    public List<string> Dismissed { get; } = [];
    public bool FixtureCreated { get; private set; }
    public bool FixtureDeleted { get; private set; }
    public bool FixtureFails { get; set; }
    public int StartStatus { get; set; } = 200;
    public int RefuseWith429Times { get; set; }
    public int StartCalls { get; private set; }
    public List<EvalAgentInfo> Agents { get; } = [];

    public Task<EvalRunStart> StartAsync(string input, bool allowsQuestions, string? sessionId, CancellationToken cancellationToken)
    {
        StartCalls++;
        if (RefuseWith429Times > 0)
        {
            RefuseWith429Times--;
            return Task.FromResult(new EvalRunStart(429, null, null, "limit"));
        }

        if (StartStatus != 200)
        {
            return Task.FromResult(new EvalRunStart(StartStatus, null, null, "refused"));
        }

        var id = "run" + Interlocked.Increment(ref _next);
        Started.Add(input);
        Runs[id] = Scripts[Math.Min(Started.Count - 1, Scripts.Count - 1)](id);
        return Task.FromResult(new EvalRunStart(200, id, sessionId ?? "s1", null));
    }

    public Task<IReadOnlyList<EvalEvent>> GetEventsAsync(string runId, CancellationToken cancellationToken)
        => Task.FromResult(Runs[runId]);

    public Task<int> AnswerAsync(string runId, string toolCallId, IReadOnlyList<IReadOnlyList<string>> selected, CancellationToken cancellationToken)
    {
        Answered.Add(toolCallId + ":" + string.Join('|', selected.Select(s => string.Join(',', s))));
        Runs[runId] = [.. Runs[runId], Ev.Make("UserQuestionAnswered", runId, data: new { toolCallId }), Ev.Make("RunCompleted", runId, "DefaultAgent", 99, new { output = "done" })];
        return Task.FromResult(200);
    }

    public Task<int> DismissAsync(string runId, string toolCallId, CancellationToken cancellationToken)
    {
        Dismissed.Add(toolCallId);
        Runs[runId] = [.. Runs[runId], Ev.Make("UserQuestionAnswered", runId, data: new { toolCallId }), Ev.Make("RunCompleted", runId, "DefaultAgent", 99, new { output = "assumed" })];
        return Task.FromResult(200);
    }

    public Task<EvalHistory> GetHistoryAsync(string sessionId, CancellationToken cancellationToken)
        => Task.FromResult(new EvalHistory(200, "embrulho casamento", "UserQuestionAsked UserQuestionAnswered"));

    public Task<IReadOnlyList<EvalAgentInfo>> ListAgentsAsync(CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<EvalAgentInfo>>(Agents);

    public Task<string?> CreateFixtureAgentAsync(string name, string systemPrompt, string modelId, CancellationToken cancellationToken)
    {
        FixtureCreated = true;
        return Task.FromResult<string?>(FixtureFails ? null : "fixture-id");
    }

    public Task DeleteAgentAsync(string agentId, CancellationToken cancellationToken)
    {
        FixtureDeleted = agentId == "fixture-id";
        return Task.CompletedTask;
    }
}

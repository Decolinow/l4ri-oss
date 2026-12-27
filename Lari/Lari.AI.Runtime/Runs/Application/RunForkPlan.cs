using System.Text.Json;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Runs.Domain;
using Microsoft.Extensions.AI;

namespace Lari.AI.Runtime.Runs.Application;

/// <summary>Why a run cannot be forked at a step.</summary>
public enum RunForkRefusal
{
    /// <summary>It can be forked.</summary>
    None,
    /// <summary>The step is in the middle of a tool round: a call requested by then had not finished.</summary>
    InsideRound,
    /// <summary>The conversation no longer holds what the run said or did up to the step.</summary>
    HistoryGone
}

/// <summary>
/// What a fork of a run starts from: the messages of its conversation up to a step, so that the tool results before it are
/// reused and never run again.
/// </summary>
/// <param name="Refusal">Why the fork is refused; <see cref="RunForkRefusal.None"/> when it is not.</param>
/// <param name="Messages">The messages of the new conversation, in order, with new ids.</param>
/// <param name="ToolsRunAfter">The tools the original run finished after the step: effects the fork does not know about.</param>
public sealed record RunForkPlan(
    RunForkRefusal Refusal,
    IReadOnlyList<ChatMessageRecord> Messages,
    IReadOnlyList<string> ToolsRunAfter)
{
    /// <summary>
    /// Plans the fork of <paramref name="runId"/> after the event <paramref name="fromSequence"/>. The run's final answer is left
    /// out: the fork writes its own.
    /// </summary>
    public static RunForkPlan Create(
        IReadOnlyList<ChatMessageRecord> history,
        IReadOnlyList<AgentRunEvent> events,
        AgentRunId runId,
        long fromSequence,
        Guid newSessionId,
        Guid newRunId)
    {
        var requested = new Dictionary<string, string>(StringComparer.Ordinal);
        var done = new HashSet<string>(StringComparer.Ordinal);
        var later = new List<string>();
        foreach (var item in events.Where(item => item.RunId == runId).OrderBy(item => item.Sequence))
        {
            if (item.Type is not (AgentRunEventType.ToolCallRequested or AgentRunEventType.ToolCallCompleted) || item.Data is null)
            {
                continue;
            }

            var data = JsonSerializer.SerializeToElement(item.Data, JsonSerializerOptions.Web);
            if (item.Type == AgentRunEventType.ToolCallRequested)
            {
                if (item.Sequence <= fromSequence && data.TryGetProperty("tools", out var tools))
                {
                    foreach (var tool in tools.EnumerateArray())
                    {
                        requested[Text(tool, "callId")] = Text(tool, "name");
                    }
                }
            }
            else if (item.Sequence <= fromSequence)
            {
                done.Add(Text(data, "toolCallId"));
            }
            else
            {
                later.Add(Text(data, "toolName"));
            }
        }

        RunForkPlan Refuse(RunForkRefusal refusal) => new(refusal, [], []);
        if (requested.Keys.Any(callId => !done.Contains(callId))) return Refuse(RunForkRefusal.InsideRound);

        var first = 0;
        while (first < history.Count && history[first].RunId != runId.Value) first++;
        if (first == history.Count) return Refuse(RunForkRefusal.HistoryGone);

        var kept = history.Take(first).ToList();
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var record in history.Skip(first).Where(record => record.RunId == runId.Value))
        {
            if (record.Role == ChatRole.Assistant)
            {
                var calls = record.AIContents.OfType<FunctionCallContent>().ToArray();
                // An answer without calls ends the run; a call that had not finished starts what is being redone. The runtime's
                // own memory recall has no tool events.
                if (calls.Length == 0 || calls.Any(call => !done.Contains(call.CallId) && !call.CallId.StartsWith("recall_", StringComparison.Ordinal)))
                {
                    break;
                }

                found.UnionWith(calls.Select(call => call.CallId));
            }

            kept.Add(record);
        }

        if (requested.Keys.Any(callId => !found.Contains(callId))) return Refuse(RunForkRefusal.HistoryGone);

        var ids = kept.ToDictionary(record => record.Id, _ => Guid.CreateVersion7());
        var messages = kept.Select(record =>
        {
            var metadata = new Dictionary<string, string>(record.Metadata);
            if (metadata.TryGetValue(ChatMessageKinds.HistoryCoveredThroughKey, out var covered)
                && Guid.TryParse(covered, out var coveredId) && ids.TryGetValue(coveredId, out var renamed))
            {
                metadata[ChatMessageKinds.HistoryCoveredThroughKey] = renamed.ToString();
            }

            var forked = record.RunId == runId.Value;
            if (forked) metadata[ChatMessageKinds.ForkedFromKey] = runId.Value.ToString();
            return record with
            {
                Id = ids[record.Id],
                SessionId = newSessionId,
                RunId = forked ? newRunId : record.RunId,
                Metadata = metadata
            };
        }).ToArray();
        return new RunForkPlan(RunForkRefusal.None, messages, later);
    }

    /// <summary>
    /// The transcript of <paramref name="runId"/> up to the event <paramref name="fromSequence"/>, without its final answer;
    /// <c>null</c> when the step is inside a round of tool calls or the run's events are gone.
    /// </summary>
    public static List<ChatMessage>? CutTranscript(
        IReadOnlyList<ChatMessage> transcript, IReadOnlyList<AgentRunEvent> events, AgentRunId runId, long fromSequence)
    {
        ArgumentNullException.ThrowIfNull(transcript);
        ArgumentNullException.ThrowIfNull(events);
        var own = new HashSet<string>(StringComparer.Ordinal);
        var requested = new HashSet<string>(StringComparer.Ordinal);
        var done = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in events.Where(item => item.RunId == runId && item.Data is not null))
        {
            if (item.Type == AgentRunEventType.ToolCallRequested)
            {
                var data = JsonSerializer.SerializeToElement(item.Data, JsonSerializerOptions.Web);
                if (!data.TryGetProperty("tools", out var tools)) continue;
                foreach (var tool in tools.EnumerateArray())
                {
                    own.Add(Text(tool, "callId"));
                    if (item.Sequence <= fromSequence) requested.Add(Text(tool, "callId"));
                }
            }
            else if (item.Type == AgentRunEventType.ToolCallCompleted && item.Sequence <= fromSequence)
            {
                done.Add(Text(JsonSerializer.SerializeToElement(item.Data, JsonSerializerOptions.Web), "toolCallId"));
            }
        }

        if (events.Count == 0 || requested.Any(callId => !done.Contains(callId))) return null;

        var kept = new List<ChatMessage>();
        foreach (var message in transcript)
        {
            // Calls of earlier runs of the transcript are not in this run's events and stay.
            if (message.Contents.OfType<FunctionCallContent>().Any(call => own.Contains(call.CallId) && !done.Contains(call.CallId))) break;
            kept.Add(message);
        }

        if (kept.Count > 0 && kept[^1].Role == ChatRole.Assistant && !kept[^1].Contents.OfType<FunctionCallContent>().Any())
        {
            kept.RemoveAt(kept.Count - 1);
        }

        return kept;
    }

    private static string Text(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) ? value.GetString() ?? string.Empty : string.Empty;
}

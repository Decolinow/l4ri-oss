using Microsoft.Extensions.AI;

namespace Lari.AI.Runtime.Agents.Application;

/// <summary>
/// Repairs a conversation so that every assistant tool call has a result and every tool result has its call,
/// the shape providers require.
/// </summary>
public static class ToolPairSanitizer
{
    /// <summary>The text recorded for a tool call whose real result was never stored.</summary>
    public const string InterruptedResult = "Tool call was interrupted before a result was recorded.";

    /// <summary>The text given for a call that a person still has to approve, so it is not read as lost.</summary>
    public const string AwaitingApprovalResult =
        "This call is still waiting for a person to approve it in the console. It has not run and it was not interrupted: do not make it again.";

    /// <summary>
    /// Returns the messages with orphan tool results dropped and a synthetic result added for each unanswered
    /// call. A valid conversation is returned with the same message instances; the input is never mutated.
    /// </summary>
    public static IReadOnlyList<ChatMessage> Sanitize(
        IReadOnlyList<ChatMessage> messages, IReadOnlySet<string>? awaitingApproval = null)
    {
        ArgumentNullException.ThrowIfNull(messages);

        var output = new List<ChatMessage>(messages.Count);
        var changed = false;
        var index = 0;
        while (index < messages.Count)
        {
            var message = messages[index];
            var callIds = message.Role == ChatRole.Assistant
                ? message.Contents.OfType<FunctionCallContent>().Select(c => c.CallId).ToList()
                : [];

            if (message.Role == ChatRole.Tool)
            {
                // A tool message outside the position right after its assistant message.
                changed = true;
                index++;
                continue;
            }

            output.Add(message);
            index++;
            if (callIds.Count == 0)
            {
                continue;
            }

            var expected = new HashSet<string>(callIds, StringComparer.Ordinal);
            var answered = new HashSet<string>(StringComparer.Ordinal);
            var toolMessages = new List<ChatMessage>();
            while (index < messages.Count && messages[index].Role == ChatRole.Tool)
            {
                var tool = messages[index];
                var kept = new List<AIContent>();
                var dropped = false;
                foreach (var content in tool.Contents)
                {
                    if (content is FunctionResultContent result && !expected.Contains(result.CallId))
                    {
                        dropped = true;
                        continue;
                    }

                    if (content is FunctionResultContent known)
                    {
                        answered.Add(known.CallId);
                    }

                    kept.Add(content);
                }

                if (dropped)
                {
                    changed = true;
                    if (kept.Count > 0)
                    {
                        toolMessages.Add(new ChatMessage(ChatRole.Tool, kept));
                    }
                }
                else
                {
                    toolMessages.Add(tool);
                }

                index++;
            }

            var missing = callIds.Where(id => !answered.Contains(id)).Distinct(StringComparer.Ordinal).ToList();
            if (missing.Count > 0)
            {
                changed = true;
                var synthetic = missing
                    .Select(id => (AIContent)new FunctionResultContent(
                        id, awaitingApproval?.Contains(id) == true ? AwaitingApprovalResult : InterruptedResult))
                    .ToList();
                if (toolMessages.Count > 0)
                {
                    var last = toolMessages[^1];
                    toolMessages[^1] = new ChatMessage(ChatRole.Tool, [.. last.Contents, .. synthetic]);
                }
                else
                {
                    toolMessages.Add(new ChatMessage(ChatRole.Tool, synthetic));
                }
            }

            output.AddRange(toolMessages);
        }

        return changed ? output : messages;
    }
}

using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Lari.Samples.Common;

/// <summary>One tool call of the current turn as a scripted model sees it: its name, its arguments as JSON and its result text.</summary>
/// <param name="Name">The tool name.</param>
/// <param name="Arguments">The arguments the model sent, as JSON text.</param>
/// <param name="Result">The result text the tool returned (or its error text).</param>
public sealed record ScriptedToolCall(string Name, string Arguments, string Result);

/// <summary>Helpers for writing the reactive rule of a <see cref="ScriptedChatClient"/>.</summary>
public static class ScriptedRequestExtensions
{
    /// <summary>
    /// The tool calls that already have a result since the last user message, in order. A rule uses it to decide the next step of
    /// the turn: nothing yet means the first tool call, and so on.
    /// </summary>
    public static IReadOnlyList<ScriptedToolCall> ToolCallsOfCurrentTurn(this ScriptedRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var lastUser = request.Messages.ToList().FindLastIndex(message => message.Role == ChatRole.User);
        var started = new Dictionary<string, FunctionCallContent>(StringComparer.Ordinal);
        var calls = new List<ScriptedToolCall>();
        foreach (var message in request.Messages.Skip(Math.Max(lastUser, 0) + 1))
        {
            foreach (var content in message.Contents)
            {
                switch (content)
                {
                    case FunctionCallContent call:
                        started[call.CallId] = call;
                        break;
                    case FunctionResultContent result:
                        started.TryGetValue(result.CallId, out var origin);
                        calls.Add(new ScriptedToolCall(
                            origin?.Name ?? string.Empty,
                            origin?.Arguments is null ? "{}" : JsonSerializer.Serialize(origin.Arguments),
                            result.Result switch
                            {
                                null => string.Empty,
                                string text => text,
                                JsonElement element => element.ToString(),
                                var other => JsonSerializer.Serialize(other)
                            }));
                        break;
                }
            }
        }

        return calls;
    }
}

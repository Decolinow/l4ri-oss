using System.Text.Json;
using System.Text.Json.Nodes;

namespace Lari.AI.Runtime.Agents.Application;

/// <summary>What a tool call is, compared with the calls just before it in the same run.</summary>
public enum RepeatedToolCallVerdict
{
    /// <summary>A new call, or the first time it is repeated: run it.</summary>
    Run,

    /// <summary>The same call as the one before it: run it, and tell the model to try another approach.</summary>
    Warn,

    /// <summary>The same call a third time in a row: do not run it, and end the run with a final answer.</summary>
    Stop,
}

/// <summary>
/// Detects an agent that keeps issuing the same tool call. Calls count as the same when the tool and the arguments (compared
/// without regard to the order of the keys) are equal, and only an unbroken series counts: any different call, or a change of data,
/// starts over, so reading a file again after editing it is not a repetition.
/// </summary>
public sealed class RepeatedToolCallTracker
{
    /// <summary>The number of identical calls in a row that ends the run.</summary>
    public const int StopAfter = 3;

    private string? _last;
    private int _run;

    /// <summary>Notes a call about to run and says what to do with it.</summary>
    /// <param name="toolName">The tool called.</param>
    /// <param name="arguments">The arguments of the call.</param>
    /// <param name="polling">
    /// True for a tool marked as polling (<c>ToolDescriptor.IsPolling</c>): it is always run, however often it is repeated, and it
    /// ends the series of the call before it like any other different call.
    /// </param>
    public RepeatedToolCallVerdict Register(string toolName, IDictionary<string, object?>? arguments, bool polling = false)
    {
        if (polling)
        {
            Reset();
            return RepeatedToolCallVerdict.Run;
        }

        var signature = $"{toolName}\n{Canonical(arguments)}";
        _run = string.Equals(signature, _last, StringComparison.Ordinal) ? _run + 1 : 1;
        _last = signature;
        return _run >= StopAfter
            ? RepeatedToolCallVerdict.Stop
            : _run == StopAfter - 1 ? RepeatedToolCallVerdict.Warn : RepeatedToolCallVerdict.Run;
    }

    /// <summary>Starts the count over, after a call changed data.</summary>
    public void Reset()
    {
        _last = null;
        _run = 0;
    }

    private static string Canonical(IDictionary<string, object?>? arguments)
    {
        if (arguments is null || arguments.Count == 0)
        {
            return string.Empty;
        }

        try
        {
            return Normalize(JsonSerializer.SerializeToNode(arguments))?.ToJsonString() ?? string.Empty;
        }
        catch (NotSupportedException)
        {
            return string.Join(',', arguments.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key}={pair.Value}"));
        }
    }

    private static JsonNode? Normalize(JsonNode? node) => node switch
    {
        JsonObject obj => new JsonObject(obj
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => KeyValuePair.Create(pair.Key, Normalize(pair.Value)))),
        JsonArray array => new JsonArray(array.Select(Normalize).ToArray()),
        JsonValue value when value.TryGetValue<string>(out var text) => JsonValue.Create(text.Trim()),
        _ => node?.DeepClone(),
    };
}

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace Lari.Samples.ResilientRuns;

/// <summary>One gate of the model: the test waits until a model call arrives at it, then lets the call go on.</summary>
public sealed class ModelGate
{
    private readonly TaskCompletionSource _arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes when a model call is waiting at the gate. The run is then in flight and its node holds the lease.</summary>
    public Task Arrived => _arrived.Task;

    /// <summary>Lets the waiting call go on.</summary>
    public void Release() => _released.TrySetResult();

    internal async Task WaitAsync(CancellationToken cancellationToken)
    {
        _arrived.TrySetResult();
        await _released.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// Holds a model call at a named gate before the scripted client answers it, until the example releases the gate or the
/// call is cancelled. An agent opts in with <c>GATE=name</c> in its system prompt. This is how one run is kept in flight
/// on one node while another node acts on it.
/// </summary>
public sealed partial class GatedChatClient(IChatClient inner) : DelegatingChatClient(inner)
{
    private readonly ConcurrentDictionary<string, ModelGate> _gates = new(StringComparer.Ordinal);

    /// <summary>The gate with this name (created on first use).</summary>
    public ModelGate Gate(string name) => _gates.GetOrAdd(name, _ => new ModelGate());

    /// <inheritdoc />
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var list = messages.ToList();
        var text = string.Join('\n', list.Select(message => message.Text));
        if (GateMarker().Match(text) is { Success: true } match)
        {
            await Gate(match.Groups[1].Value).WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        await foreach (var update in base.GetStreamingResponseAsync(list, options, cancellationToken).ConfigureAwait(false))
        {
            yield return update;
        }
    }

    [GeneratedRegex(@"GATE=([a-z0-9\-]+)")]
    private static partial Regex GateMarker();
}

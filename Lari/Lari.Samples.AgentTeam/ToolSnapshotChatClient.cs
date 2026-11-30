using Microsoft.Extensions.AI;

namespace Lari.Samples.AgentTeam;

/// <summary>
/// Wraps a chat client and records, at the moment of each call, the names of the tools the runtime offered. The runtime passes
/// one mutable <see cref="ChatOptions"/> object and replaces its tool list after a skill is read, so a recorded request's
/// <c>Options.Tools</c> shows the latest list rather than the list of that call; this snapshot keeps the list as it was.
/// </summary>
public sealed class ToolSnapshotChatClient(IChatClient inner) : IChatClient
{
    private readonly object _gate = new();
    private readonly List<IReadOnlyList<string>> _snapshots = [];
    private readonly List<IReadOnlyList<string>> _ordered = [];

    /// <summary>The offered tool names of every call in the order the runtime sent them (what a provider's prompt cache sees).</summary>
    public IReadOnlyList<IReadOnlyList<string>> OrderedSnapshots
    {
        get
        {
            lock (_gate)
            {
                return _ordered.ToArray();
            }
        }
    }

    /// <summary>The offered tool names of every call, in call order (sorted, so the list is stable).</summary>
    public IReadOnlyList<IReadOnlyList<string>> Snapshots
    {
        get
        {
            lock (_gate)
            {
                return _snapshots.ToArray();
            }
        }
    }

    /// <inheritdoc />
    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        Snapshot(options);
        return inner.GetResponseAsync(messages, options, cancellationToken);
    }

    /// <inheritdoc />
    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        Snapshot(options);
        return inner.GetStreamingResponseAsync(messages, options, cancellationToken);
    }

    /// <inheritdoc />
    public object? GetService(Type serviceType, object? serviceKey = null) => inner.GetService(serviceType, serviceKey);

    /// <inheritdoc />
    public void Dispose() => inner.Dispose();

    private void Snapshot(ChatOptions? options)
    {
        var sent = (options?.Tools ?? []).OfType<AIFunction>().Select(tool => tool.Name).ToList();
        var names = sent.Order(StringComparer.Ordinal).ToList();
        lock (_gate)
        {
            _ordered.Add(sent);
            _snapshots.Add(names);
        }
    }
}

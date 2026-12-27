using System.Net;
using Microsoft.Extensions.AI;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Faults;

/// <summary>
/// A chat client that plays a queue of scripted turns, one per streaming request, and records every
/// request it receives. A turn can misbehave on demand: throw, cancel, rate limit or hang.
/// </summary>
internal sealed class ScriptedChatClient : IChatClient
{
    private readonly Queue<ScriptedTurn> _turns;

    public ScriptedChatClient(IEnumerable<ScriptedTurn> turns)
    {
        _turns = new Queue<ScriptedTurn>(turns);
    }

    /// <summary>Every request the client received, in order.</summary>
    public List<List<ChatMessage>> Requests { get; } = [];

    /// <summary>The options of every request, in the same order as <see cref="Requests"/>.</summary>
    public List<ChatOptions?> Options { get; } = [];

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        Requests.Add(messages.ToList());
        Options.Add(options);
        if (_turns.Count == 0)
        {
            throw new InvalidOperationException("The scripted chat client has no turn left.");
        }

        return _turns.Dequeue().Play(cancellationToken);
    }

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public object? GetService(Type serviceType, object? serviceKey = null)
        => serviceType == typeof(ChatClientMetadata)
            ? new ChatClientMetadata("scripted", null, "scripted-model")
            : null;

    public void Dispose()
    {
    }
}

/// <summary>One model turn: the updates the client streams, and how the stream ends.</summary>
internal sealed record ScriptedTurn
{
    private readonly Func<CancellationToken, IAsyncEnumerable<ChatResponseUpdate>> _play;

    private ScriptedTurn(Func<CancellationToken, IAsyncEnumerable<ChatResponseUpdate>> play)
    {
        _play = play;
    }

    public IAsyncEnumerable<ChatResponseUpdate> Play(CancellationToken cancellationToken) => _play(cancellationToken);

    public static ScriptedTurn Text(string text)
        => new(_ => TextUpdates(text));

    /// <summary>Calls with blank or repeated ids and null or mistyped arguments are allowed on purpose.</summary>
    public static ScriptedTurn Calls(params (string Name, string CallId, IDictionary<string, object?>? Arguments)[] calls)
        => new(_ => CallUpdates(calls));

    /// <summary>The same turn followed by a usage update.</summary>
    public ScriptedTurn WithUsage(int input, int output)
    {
        var inner = _play;
        return new ScriptedTurn(token => WithUsageUpdates(inner(token), input, output));
    }

    /// <summary>Streams <paramref name="updates"/> text updates, then throws <paramref name="error"/>.</summary>
    public static ScriptedTurn ThrowAfter(int updates, Exception error)
        => new(_ => Failing(updates, error, cancelSource: null));

    /// <summary>Streams <paramref name="updates"/> text updates, cancels <paramref name="source"/>, then throws a cancellation.</summary>
    public static ScriptedTurn CancelAfter(int updates, CancellationTokenSource source)
        => new(_ => Failing(updates, error: null, source));

    /// <summary>Fails with a rate-limit response before the first update.</summary>
    public static ScriptedTurn RateLimited()
        => new(_ => Failing(
            0,
            new HttpRequestException("Too many requests.", inner: null, HttpStatusCode.TooManyRequests),
            cancelSource: null));

    /// <summary>Never produces an update; ends only when the token is cancelled.</summary>
    public static ScriptedTurn Hang()
        => new(Hanging);

    private static async IAsyncEnumerable<ChatResponseUpdate> TextUpdates(string text)
    {
        yield return new ChatResponseUpdate { Contents = { new TextContent(text) } };
        await Task.Yield();
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> CallUpdates(
        (string Name, string CallId, IDictionary<string, object?>? Arguments)[] calls)
    {
        var update = new ChatResponseUpdate();
        foreach (var (name, callId, arguments) in calls)
        {
            update.Contents.Add(new FunctionCallContent(callId, name, arguments));
        }

        yield return update;
        await Task.Yield();
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> WithUsageUpdates(
        IAsyncEnumerable<ChatResponseUpdate> inner,
        int input,
        int output)
    {
        await foreach (var update in inner)
        {
            yield return update;
        }

        yield return new ChatResponseUpdate
        {
            Contents =
            {
                new UsageContent(new UsageDetails { InputTokenCount = input, OutputTokenCount = output })
            }
        };
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Failing(
        int updates,
        Exception? error,
        CancellationTokenSource? cancelSource)
    {
        for (var i = 0; i < updates; i++)
        {
            yield return new ChatResponseUpdate { Contents = { new TextContent($"part-{i}") } };
            await Task.Yield();
        }

        await Task.Yield();
        if (cancelSource is not null)
        {
            await cancelSource.CancelAsync();
            throw new OperationCanceledException(cancelSource.Token);
        }

        throw error!;
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Hanging(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken);
        yield break;
    }
}

using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Providers.Recording;

/// <summary>
/// Records every completed call of the wrapped chat client into a JSON Lines file, with secrets masked, so that
/// <see cref="ReplayChatClient"/> can play the run again without a model. Nothing is recorded unless a host wraps its
/// client in this class. Calls that fail or are cancelled are not written.
/// </summary>
/// <remarks>
/// A recording holds prompts, answers, tool arguments and tool results. Masking recognizes secrets by shape and by name;
/// it does not remove personal data (see <see cref="ChatRecordingOptions.Redact"/>). Read a recording before sharing it.
/// </remarks>
public sealed class RecordingChatClient : DelegatingChatClient
{
    private readonly object _gate = new();
    private readonly string _path;
    private readonly ChatRecordingOptions _options;
    private readonly ILogger<RecordingChatClient>? _logger;
    private int _next;
    private bool _started;

    /// <summary>Wraps <paramref name="inner"/>.</summary>
    /// <param name="inner">The client that answers the calls.</param>
    /// <param name="path">The recording file. The first call written replaces an existing file.</param>
    /// <param name="options">Additional secrets to mask.</param>
    /// <param name="logger">Receives a warning when a call cannot be written.</param>
    public RecordingChatClient(
        IChatClient inner,
        string path,
        ChatRecordingOptions? options = null,
        ILogger<RecordingChatClient>? logger = null)
        : base(inner)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = Path.GetFullPath(path);
        _options = options ?? new ChatRecordingOptions();
        _logger = logger;
    }

    /// <inheritdoc />
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var list = messages.ToList();
        var call = Begin(list, options);
        var response = await base.GetResponseAsync(list, options, cancellationToken).ConfigureAwait(false);
        Write(call, response);
        return response;
    }

    /// <inheritdoc />
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var list = messages.ToList();
        var call = Begin(list, options);
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in base.GetStreamingResponseAsync(list, options, cancellationToken).ConfigureAwait(false))
        {
            updates.Add(update);
            yield return update;
        }

        // Joined before masking: a secret split between two deltas is only recognizable as a whole.
        Write(call, updates.ToChatResponse());
    }

    // The request is taken before the call, because the caller may change its message list afterwards.
    private (int Index, JsonObject? Request) Begin(List<ChatMessage> messages, ChatOptions? options)
    {
        var index = Interlocked.Increment(ref _next) - 1;
        try
        {
            return (index, ChatRecordingFormat.Request(messages, options, _options));
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException)
        {
            _logger?.LogWarning(exception, "Call {Index} is recorded without its request: it cannot be serialized.", index);
            return (index, null);
        }
    }

    private void Write((int Index, JsonObject? Request) call, ChatResponse response)
    {
        try
        {
            var line = new JsonObject
            {
                ["index"] = call.Index,
                ["request"] = call.Request,
                ["response"] = ChatRecordingFormat.Response(response, _options)
            }.ToJsonString() + "\n";
            lock (_gate)
            {
                if (!_started)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                    File.WriteAllText(_path, string.Empty);
                    _started = true;
                }

                File.AppendAllText(_path, line);
            }
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            // Recording is a side channel: it must never fail the run it observes.
            _logger?.LogWarning(exception, "Call {Index} could not be written to the recording.", call.Index);
        }
    }
}

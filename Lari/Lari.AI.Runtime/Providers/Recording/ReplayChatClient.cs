using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Providers.Recording;

/// <summary>
/// Answers model calls from a file written by <see cref="RecordingChatClient"/>, in the recorded order and without a
/// model. A request that differs from the recorded one is still answered, and is reported as a warning and in
/// <see cref="Divergences"/>. Asking for more calls than were recorded throws <see cref="InvalidOperationException"/>.
/// </summary>
/// <remarks>Masked values stay masked: a tool call that was recorded with a secret argument replays with <c>[redacted]</c>.</remarks>
public sealed class ReplayChatClient : IChatClient
{
    private readonly object _gate = new();
    private readonly List<(JsonObject? Request, string Response)> _calls;
    private readonly List<string> _divergences = [];
    private readonly ChatRecordingOptions _options;
    private readonly ILogger<ReplayChatClient>? _logger;
    private int _next;

    /// <summary>Loads a recording.</summary>
    /// <param name="path">The recording file.</param>
    /// <param name="options">The same masking options the recording was made with.</param>
    /// <param name="logger">Receives the divergence warnings.</param>
    public ReplayChatClient(string path, ChatRecordingOptions? options = null, ILogger<ReplayChatClient>? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _options = options ?? new ChatRecordingOptions();
        _logger = logger;
        _calls = File.ReadLines(path)
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Select(line => JsonNode.Parse(line)!.AsObject())
            .OrderBy(line => (int)line["index"]!)
            .Select(line => (line["request"]?.DeepClone() as JsonObject, line["response"]!.ToJsonString()))
            .ToList();
    }

    /// <summary>When true, a request that differs from the recorded one throws instead of being answered (default false).</summary>
    public bool Strict { get; init; }

    /// <summary>One entry per call whose request differed from the recording. Returns a snapshot.</summary>
    public IReadOnlyList<string> Divergences
    {
        get
        {
            lock (_gate)
            {
                return _divergences.ToArray();
            }
        }
    }

    /// <summary>The number of recorded calls not yet played.</summary>
    public int RemainingCalls
    {
        get
        {
            lock (_gate)
            {
                return _calls.Count - _next;
            }
        }
    }

    /// <inheritdoc />
    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Play(messages, options));
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var update in Play(messages, options).ToChatResponseUpdates())
        {
            yield return update;
        }
    }

    /// <inheritdoc />
    public object? GetService(Type serviceType, object? serviceKey = null)
        => serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    /// <inheritdoc />
    public void Dispose()
    {
    }

    private ChatResponse Play(IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        var actual = ChatRecordingFormat.Request(messages, options, _options);
        lock (_gate)
        {
            if (_next >= _calls.Count)
            {
                throw new InvalidOperationException(
                    $"The recording has {_calls.Count} calls and the run asked for one more.");
            }

            var (request, response) = _calls[_next];
            if (request is not null && ChatRecordingFormat.Difference(request, actual) is { } difference)
            {
                var divergence = $"Call {_next}: {difference}.";
                _divergences.Add(divergence);
                if (Strict)
                {
                    throw new InvalidOperationException($"The replay diverged from the recording. {divergence}");
                }

                _logger?.LogWarning("The replay diverged from the recording. {Divergence}", divergence);
            }

            _next++;
            return JsonSerializer.Deserialize<ChatResponse>(response, ChatRecordingFormat.Json)
                ?? throw new InvalidOperationException($"Call {_next - 1} of the recording has no response.");
        }
    }
}

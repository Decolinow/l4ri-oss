using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Core.Voice.Domain;
using Lari.AI.Core.Voice.Ports;
using Lari.AI.Providers.LocalSpeech.Configuration;
using Lari.AI.Providers.LocalSpeech.Http;

namespace Lari.AI.Providers.LocalSpeech.Transcription;

internal sealed class LocalSpeechStreamingTranscriptionClient(LocalSpeechConnection connection) : IStreamingTranscriptionClient
{
    public async Task<IStreamingTranscriptionSession> OpenAsync(
        StreamingTranscriptionRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var socket = new ClientWebSocket();
        // The service drops idle connections, and a session has to survive the silence between two utterances.
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(10);
        if (connection.Token is not null)
        {
            socket.Options.SetRequestHeader("Authorization", $"Bearer {connection.Token}");
        }

        var invoker = new HttpMessageInvoker(LocalSpeechHttpHandler.Create());
        var session = new LocalSpeechStreamingSession(socket, invoker, request);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(connection.Options.TimeoutSeconds));
        try
        {
            var uri = new UriBuilder(connection.Resolve("v1/stream"));
            uri.Scheme = uri.Scheme == Uri.UriSchemeHttps ? Uri.UriSchemeWss : Uri.UriSchemeWs;
            await socket.ConnectAsync(uri.Uri, invoker, timeout.Token).ConfigureAwait(false);
            await session.StartAsync(timeout.Token).ConfigureAwait(false);
            await session.ExpectReadyAsync(timeout.Token).ConfigureAwait(false);
            return session;
        }
        catch (Exception exception)
        {
            await session.DisposeAsync().ConfigureAwait(false);
            if (exception is WebSocketException or HttpRequestException
                || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                throw new LariException(LariErrorCategory.ModelUnavailable, "The voice service could not be reached.", exception);
            }

            throw;
        }
    }
}

internal sealed class LocalSpeechStreamingSession(
    ClientWebSocket socket, HttpMessageInvoker invoker, StreamingTranscriptionRequest request) : IStreamingTranscriptionSession
{
    private const int MaxSentMessageBytes = 1024 * 1024;
    private const int MaxReceivedMessageBytes = 4 * 1024 * 1024;
    private const double BytesPerSecond =
        VoiceAudio.StreamingSampleRate * VoiceAudio.StreamingChannels * VoiceAudio.StreamingBitsPerSample / 8;

    // Utterances that were ended and still wait for their final result, oldest first.
    private readonly ConcurrentQueue<(double Start, double End)> _ended = new();
    private long _totalBytes;
    private long _utteranceStartBytes;
    private bool _active;
    private volatile bool _completed;

    public async ValueTask StartAsync(CancellationToken cancellationToken)
    {
        var start = new Dictionary<string, object> { ["type"] = "start", ["partials"] = request.PartialResults };
        if (!string.IsNullOrWhiteSpace(request.LanguageCode))
        {
            start["language"] = request.LanguageCode.Trim();
        }

        await SendJsonAsync(start, cancellationToken).ConfigureAwait(false);
        _utteranceStartBytes = _totalBytes;
        _active = true;
    }

    public async Task ExpectReadyAsync(CancellationToken cancellationToken)
    {
        using var message = await ReceiveAsync(cancellationToken).ConfigureAwait(false) ?? throw Closed();
        if (Type(message.RootElement) != "ready")
        {
            throw Failure(message.RootElement);
        }
    }

    public async ValueTask SendAsync(ReadOnlyMemory<byte> pcm, CancellationToken cancellationToken = default)
    {
        ThrowIfCompleted();
        if (!_active)
        {
            await StartAsync(cancellationToken).ConfigureAwait(false);
        }

        for (var offset = 0; offset < pcm.Length; offset += MaxSentMessageBytes)
        {
            var piece = pcm.Slice(offset, Math.Min(MaxSentMessageBytes, pcm.Length - offset));
            await socket.SendAsync(piece, WebSocketMessageType.Binary, endOfMessage: true, cancellationToken).ConfigureAwait(false);
        }

        _totalBytes += pcm.Length;
    }

    public async ValueTask EndUtteranceAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfCompleted();
        if (!_active)
        {
            await StartAsync(cancellationToken).ConfigureAwait(false);
        }

        _ended.Enqueue((_utteranceStartBytes / BytesPerSecond, _totalBytes / BytesPerSecond));
        _active = false;
        await SendJsonAsync(new Dictionary<string, object> { ["type"] = "end" }, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask CompleteAsync(CancellationToken cancellationToken = default)
    {
        if (_completed)
        {
            return;
        }

        if (_active && _totalBytes > _utteranceStartBytes)
        {
            await EndUtteranceAsync(cancellationToken).ConfigureAwait(false);
        }

        _completed = true;
        // The service answers in order, so the pending final arrives before its side of the close.
        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, cancellationToken).ConfigureAwait(false);
    }

    public async IAsyncEnumerable<TranscriptionUpdate> ReadUpdatesAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        while (true)
        {
            TranscriptionUpdate? update = null;
            using (var message = await ReceiveAsync(cancellationToken).ConfigureAwait(false))
            {
                if (message is null)
                {
                    if (_completed && _ended.IsEmpty)
                    {
                        yield break;
                    }

                    throw Closed();
                }

                var root = message.RootElement;
                switch (Type(root))
                {
                    case "partial":
                        var start = _ended.TryPeek(out var pending) ? pending.Start : _utteranceStartBytes / BytesPerSecond;
                        update = new TranscriptionUpdate(Text(root), IsFinal: false)
                        {
                            StartSeconds = start,
                            EndSeconds = start + Number(root, "audioMs") / 1000
                        };
                        break;
                    case "final":
                        var known = _ended.TryDequeue(out var span);
                        update = new TranscriptionUpdate(Text(root), IsFinal: true)
                        {
                            StartSeconds = known ? span.Start : null,
                            EndSeconds = known ? span.End : null,
                            Language = root.TryGetProperty("language", out var language) ? language.GetString() : null,
                            Confidence = Number(root, "confidence"),
                            Usage = new GenerationUsage(DurationSeconds: Number(root, "durationMs") / 1000)
                        };
                        break;
                    case "error":
                        throw Failure(root);
                }
            }

            if (update is not null)
            {
                yield return update;
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        socket.Dispose();
        invoker.Dispose();
        return ValueTask.CompletedTask;
    }

    private ValueTask SendJsonAsync(Dictionary<string, object> message, CancellationToken cancellationToken)
        => socket.SendAsync(
            JsonSerializer.SerializeToUtf8Bytes(message).AsMemory(), WebSocketMessageType.Text, endOfMessage: true, cancellationToken);

    /// <summary>The next message, or <c>null</c> when the service closed the connection.</summary>
    private async Task<JsonDocument?> ReceiveAsync(CancellationToken cancellationToken)
    {
        using var message = new MemoryStream();
        var buffer = new byte[8192];
        try
        {
            ValueWebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return null;
                }

                if (message.Length + result.Count > MaxReceivedMessageBytes)
                {
                    throw new LariException(LariErrorCategory.ProviderError, "The voice service sent a message that is too large.");
                }

                message.Write(buffer, 0, result.Count);
            }
            while (!result.EndOfMessage);

            return JsonDocument.Parse(message.ToArray());
        }
        catch (WebSocketException exception)
        {
            throw new LariException(LariErrorCategory.ModelUnavailable, "The connection to the voice service was lost.", exception);
        }
        catch (JsonException exception)
        {
            throw new LariException(LariErrorCategory.ProviderError, "The voice service sent an invalid message.", exception);
        }
    }

    private void ThrowIfCompleted()
    {
        if (_completed)
        {
            throw new InvalidOperationException("The transcription session was completed.");
        }
    }

    private static LariException Closed()
        => new(LariErrorCategory.ModelUnavailable, "The voice service closed the transcription session.");

    private static LariException Failure(JsonElement message)
    {
        var code = message.TryGetProperty("code", out var value) ? value.GetString() : null;
        var category = code switch
        {
            "language_invalid" or "audio_too_long" or "message_invalid" or "not_started" => LariErrorCategory.InvalidRequest,
            "busy" or "stt_unavailable" => LariErrorCategory.ModelUnavailable,
            _ => LariErrorCategory.ProviderError
        };
        return new LariException(category, $"The voice service refused the transcription ({code ?? "unexpected_message"}).");
    }

    private static string? Type(JsonElement message) => message.TryGetProperty("type", out var type) ? type.GetString() : null;

    private static string Text(JsonElement message)
        => message.TryGetProperty("text", out var text) ? text.GetString() ?? string.Empty : string.Empty;

    private static double? Number(JsonElement message, string name)
        => message.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : null;
}

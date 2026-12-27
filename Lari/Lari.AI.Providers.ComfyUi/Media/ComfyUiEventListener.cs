using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text.Json;

namespace Lari.AI.Providers.ComfyUi.Media;

/// <summary>
/// Listens to the <c>/ws</c> events of the server for the end of one job, so the client reads the history as soon as the job
/// ends. It is only a signal: the history stays the source of truth, and a socket that cannot be opened or drops leaves the
/// job to polling.
/// </summary>
internal sealed class ComfyUiEventListener : IAsyncDisposable
{
    private const int MaxMessageBytes = 65_536;
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);

    private readonly WebSocket _socket;
    private readonly CancellationTokenSource _stop = new();

    private ComfyUiEventListener(WebSocket socket, string promptId)
    {
        _socket = socket;
        Signal = ListenAsync(promptId);
    }

    /// <summary>Completes when the job ended or the socket stopped telling.</summary>
    public Task Signal { get; }

    private bool _taken;

    /// <summary>
    /// True once, after <see cref="Signal"/> completed. The job may end while a history read is in flight, so the signal is
    /// still owed one read without a pause.
    /// </summary>
    public bool TryTakeSignal()
    {
        if (_taken || !Signal.IsCompleted)
        {
            return false;
        }

        _taken = true;
        return true;
    }

    public static Func<Uri, CancellationToken, Task<WebSocket>> Connector(HttpMessageInvoker invoker, string authToken)
        => async (uri, cancellationToken) =>
        {
            var socket = new ClientWebSocket();
            try
            {
                if (!string.IsNullOrEmpty(authToken))
                {
                    socket.Options.SetRequestHeader("Authorization", new AuthenticationHeaderValue("Bearer", authToken).ToString());
                }

                await socket.ConnectAsync(uri, invoker, cancellationToken).ConfigureAwait(false);
                return socket;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        };

    public static async Task<ComfyUiEventListener?> TryStartAsync(
        Func<Uri, CancellationToken, Task<WebSocket>> connect, Uri uri, string promptId, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(ConnectTimeout);
        try
        {
            return new ComfyUiEventListener(await connect(uri, limit.Token).ConfigureAwait(false), promptId);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested
            && exception is WebSocketException or HttpRequestException or OperationCanceledException or InvalidOperationException)
        {
            return null;
        }
    }

    private async Task ListenAsync(string promptId)
    {
        await Task.Yield();
        var buffer = new byte[MaxMessageBytes];
        var length = 0;
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var received = await _socket.ReceiveAsync(
                    new ArraySegment<byte>(buffer, length, buffer.Length - length), _stop.Token).ConfigureAwait(false);
                if (received.MessageType == WebSocketMessageType.Close)
                {
                    return;
                }

                length += received.Count;
                if (!received.EndOfMessage)
                {
                    // A larger message (a preview) is not an event this needs: drop what was read and go on.
                    length = length == buffer.Length ? 0 : length;
                    continue;
                }

                var ended = received.MessageType == WebSocketMessageType.Text && IsEnd(buffer.AsMemory(0, length), promptId);
                length = 0;
                if (ended)
                {
                    return;
                }
            }
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException)
        {
            // Polling goes on.
        }
    }

    private static bool IsEnd(ReadOnlyMemory<byte> message, string promptId)
    {
        try
        {
            using var document = JsonDocument.Parse(message);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
                || !data.TryGetProperty("prompt_id", out var id) || id.ValueKind != JsonValueKind.String
                || !string.Equals(id.GetString(), promptId, StringComparison.Ordinal))
            {
                return false;
            }

            return type.GetString() switch
            {
                "execution_success" or "execution_error" or "execution_interrupted" => true,
                "executing" => data.TryGetProperty("node", out var node) && node.ValueKind == JsonValueKind.Null,
                _ => false
            };
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        _socket.Abort();
        await Signal.ConfigureAwait(false);
        _socket.Dispose();
        _stop.Dispose();
    }
}

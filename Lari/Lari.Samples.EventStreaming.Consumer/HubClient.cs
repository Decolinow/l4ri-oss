using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace Lari.Samples.EventStreaming.Consumer;

/// <summary>An error the hub returned for an invocation (for example access denied).</summary>
public sealed class HubInvocationException(string message) : Exception(message);

/// <summary>
/// A minimal client for the SignalR JSON hub protocol over a WebSocket, enough for the LARI run hub:
/// handshake, invocation with completion, and the server-to-client <c>OnEvent</c> call. A tool decision arrives as the run event <c>ApprovalDecided</c> on that call.
/// </summary>
/// <remarks>
/// A real consumer uses <c>Microsoft.AspNetCore.SignalR.Client</c> (<c>HubConnection</c>), which also negotiates the
/// transport, reconnects and handles keep-alive. This sample uses its own small client only because that package is not
/// in this repository's central package management; the wire format used here is the documented JSON protocol (records
/// separated by the 0x1E character). It connects without negotiation, which the server allows for WebSockets, and has no
/// reconnect: a caller that loses the socket opens a new client and subscribes again with the last sequence it saw.
/// </remarks>
public sealed class HubClient : IAsyncDisposable
{
    private const char RecordSeparator = '\u001e';

    private readonly WebSocket _socket;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pending = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly Task _receiveLoop;
    private int _invocationCounter;

    private HubClient(WebSocket socket, Action<RunEventView>? onEvent)
    {
        _socket = socket;
        OnEvent = onEvent;
        _receiveLoop = Task.Run(ReceiveLoopAsync);
    }

    /// <summary>Called for each <c>OnEvent</c> the hub sends (history and live tail alike).</summary>
    public Action<RunEventView>? OnEvent { get; set; }

    /// <summary>
    /// Opens a socket to <paramref name="hubUri"/> (an <c>http</c> or <c>ws</c> address of the hub path) and completes
    /// the handshake. The token is sent as the <c>access_token</c> query value, which the LARI bearer handler accepts on
    /// the hub path, because a browser cannot set headers on a WebSocket. Use this only over a loopback or TLS address.
    /// </summary>
    public static async Task<HubClient> ConnectAsync(
        Uri hubUri,
        string accessToken,
        Action<RunEventView>? onEvent = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hubUri);
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        var builder = new UriBuilder(hubUri)
        {
            Scheme = hubUri.Scheme == Uri.UriSchemeHttps || hubUri.Scheme == "wss" ? "wss" : "ws",
            Query = "access_token=" + Uri.EscapeDataString(accessToken)
        };

        var socket = new ClientWebSocket();
        try
        {
            await socket.ConnectAsync(builder.Uri, cancellationToken).ConfigureAwait(false);
            var handshake = Encoding.UTF8.GetBytes("{\"protocol\":\"json\",\"version\":1}" + RecordSeparator);
            await socket.SendAsync(handshake, WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);

            var buffer = new byte[4096];
            var result = await socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
            var reply = Encoding.UTF8.GetString(buffer, 0, result.Count);
            if (!reply.StartsWith("{}", StringComparison.Ordinal))
            {
                throw new HubInvocationException("The hub refused the handshake.");
            }

            return new HubClient(socket, onEvent);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Invokes a hub method and completes when the server's completion message arrives. A method that streams until a
    /// run ends (<c>SubscribeRun</c>) completes only then, and the server handles one invocation per connection at a
    /// time, so send approvals and other commands on a second connection.
    /// </summary>
    public async Task InvokeAsync(string target, object?[] arguments, CancellationToken cancellationToken = default)
    {
        var invocationId = Interlocked.Increment(ref _invocationCounter).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[invocationId] = completion;

        var message = JsonSerializer.Serialize(new { type = 1, invocationId, target, arguments }) + RecordSeparator;
        await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _socket.SendAsync(
                Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _sendGate.Release();
        }

        using var registration = cancellationToken.Register(() => completion.TrySetCanceled(cancellationToken));
        await completion.Task.ConfigureAwait(false);
    }

    private async Task ReceiveLoopAsync()
    {
        var buffer = new byte[16 * 1024];
        var pending = new StringBuilder();
        try
        {
            while (!_lifetime.IsCancellationRequested && _socket.State == WebSocketState.Open)
            {
                var result = await _socket.ReceiveAsync(buffer, _lifetime.Token).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }

                pending.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
                var text = pending.ToString();
                var lastSeparator = text.LastIndexOf(RecordSeparator);
                if (lastSeparator < 0)
                {
                    continue;
                }

                pending.Clear().Append(text, lastSeparator + 1, text.Length - lastSeparator - 1);
                foreach (var record in text[..lastSeparator].Split(RecordSeparator, StringSplitOptions.RemoveEmptyEntries))
                {
                    Dispatch(record);
                }
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or WebSocketException or ObjectDisposedException)
        {
            // The socket closed or the client is being disposed: fall through and fail whatever is still waiting.
        }
        finally
        {
            foreach (var waiter in _pending.Values)
            {
                waiter.TrySetException(new HubInvocationException("The connection closed."));
            }
        }
    }

    private void Dispatch(string record)
    {
        using var document = JsonDocument.Parse(record);
        var root = document.RootElement;
        if (!root.TryGetProperty("type", out var typeElement))
        {
            return;
        }

        switch (typeElement.GetInt32())
        {
            case 1 when root.TryGetProperty("target", out var target):
                var arguments = root.GetProperty("arguments");
                if (target.GetString() == "OnEvent")
                {
                    OnEvent?.Invoke(RunEventView.FromJson(arguments[0]));
                }

                break;
            case 3 when root.TryGetProperty("invocationId", out var id)
                && _pending.TryRemove(id.GetString() ?? string.Empty, out var waiter):
                if (root.TryGetProperty("error", out var error))
                {
                    waiter.TrySetException(new HubInvocationException(error.GetString() ?? "The hub reported an error."));
                }
                else
                {
                    waiter.TrySetResult(root.Clone());
                }

                break;
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _lifetime.CancelAsync().ConfigureAwait(false);
        try
        {
            if (_socket.State == WebSocketState.Open)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", timeout.Token).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or WebSocketException)
        {
            // Best effort: the connection is being dropped anyway.
        }

        try
        {
            await _receiveLoop.ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OperationCanceledException)
        {
        }

        _socket.Dispose();
        _lifetime.Dispose();
    }
}

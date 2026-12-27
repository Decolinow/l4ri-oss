using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lari.AI.Core.Home.Domain;
using Lari.AI.Core.Secrets.Domain;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Integrations.HomeAssistant;

/// <summary>
/// The open socket of one saved connection: it keeps the states in memory, checks health by ping and reconnects. A refused
/// token stops it, so the home is not hammered with a token it rejects.
/// </summary>
internal sealed class HomeAssistantSession : IAsyncDisposable
{
    private const int MaxMessageBytes = 32 * 1024 * 1024;

    private readonly HomeAssistantOptions _options;
    private readonly HomeOptions _home;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;
    private readonly Action<HomeStateChange> _publish;
    private readonly Func<HomeHealth, CancellationToken, Task> _save;
    private readonly HomeAssistantStates _states = new();
    private readonly object _gate = new();
    private readonly SemaphoreSlim _sending = new(1, 1);
    private readonly CancellationTokenSource _stopping = new();
    private readonly TaskCompletionSource _firstOutcome = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task _loop = Task.CompletedTask;
    private HomeConnectionStatus _status = HomeConnectionStatus.Unreachable;
    private DateTimeOffset? _lastSeenAt;
    private long _lastId;

    public HomeAssistantSession(
        Uri baseUrl, EncryptedValue token, DateTimeOffset? lastSeenAt, HomeAssistantOptions options, HomeOptions home,
        TimeProvider clock, ILogger logger, Action<HomeStateChange> publish, Func<HomeHealth, CancellationToken, Task> save)
    {
        BaseUrl = baseUrl;
        Token = token;
        _lastSeenAt = lastSeenAt;
        _options = options;
        _home = home;
        _clock = clock;
        _logger = logger;
        _publish = publish;
        _save = save;
    }

    public Uri BaseUrl { get; }

    public EncryptedValue Token { get; }

    /// <summary>Where to send requests; <c>null</c> when the session cannot connect.</summary>
    public HomeAssistantEndpoint? Endpoint { get; private set; }

    /// <summary>Why the last attempt failed, without the token.</summary>
    public string? Detail { get; private set; }

    public HomeHealth Health
    {
        get { lock (_gate) return new HomeHealth(_status, _lastSeenAt); }
    }

    public int EntityCount
    {
        get { lock (_gate) return _states.Count; }
    }

    public void Start(HomeAssistantEndpoint endpoint)
    {
        Endpoint = endpoint;
        _loop = Task.Run(() => RunAsync(endpoint));
    }

    /// <summary>Marks a session that will never connect.</summary>
    public void Fail(HomeConnectionStatus status, string detail)
    {
        lock (_gate) _status = status;
        Detail = detail;
        _firstOutcome.TrySetResult();
    }

    public async Task WaitFirstOutcomeAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            await _firstOutcome.Task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // The caller reads what is known now.
        }
    }

    // A tenant may show longer names than the installation default; the tools cut to what each one saved.
    private int CutLength => Math.Max(_home.NameMaxLength, HomeLimits.LongestName);

    public HomeEntity? Find(string entityId)
    {
        lock (_gate) return _states.Find(entityId, CutLength);
    }

    public IReadOnlyList<HomeEntity> List()
    {
        lock (_gate)
            return [.. _states.EntityIds.Order(StringComparer.Ordinal).Select(id => _states.Find(id, CutLength)!)];
    }

    /// <summary>The home refused the token on a REST request.</summary>
    public async Task RejectAsync()
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
        await _loop.ConfigureAwait(false);
        Detail = "The home refused the token.";
        await SetStatusAsync(HomeConnectionStatus.TokenRejected, CancellationToken.None).ConfigureAwait(false);
        _firstOutcome.TrySetResult();
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
        await _loop.ConfigureAwait(false);
        _firstOutcome.TrySetResult();
        Endpoint?.Dispose();
    }

    private async Task RunAsync(HomeAssistantEndpoint endpoint)
    {
        var delay = _options.ReconnectDelay;
        while (!_stopping.IsCancellationRequested)
        {
            var rejected = false;
            try
            {
                rejected = !await ConnectAndReadAsync(endpoint, () => delay = _options.ReconnectDelay).ConfigureAwait(false);
                Detail = rejected ? "The home refused the token." : "The home closed the connection.";
            }
            catch (Exception exception)
            {
                if (_stopping.IsCancellationRequested) return;
                Detail = exception is OperationCanceledException ? "The home did not answer in time." : "The home does not answer.";
                _logger.LogDebug(exception, "The connection with a home failed.");
            }

            if (_stopping.IsCancellationRequested) return;
            await SetStatusAsync(
                rejected ? HomeConnectionStatus.TokenRejected : HomeConnectionStatus.Unreachable, _stopping.Token).ConfigureAwait(false);
            _firstOutcome.TrySetResult();
            if (rejected) return;

            try
            {
                await Task.Delay(delay, _stopping.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, _options.MaxReconnectDelay.Ticks));
        }
    }

    // False when the token is refused; returns or throws when the connection ends.
    private async Task<bool> ConnectAndReadAsync(HomeAssistantEndpoint endpoint, Action connected)
    {
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
        ending.CancelAfter(_options.ConnectTimeout);
        using var socket = await endpoint.OpenSocketAsync(ending.Token).ConfigureAwait(false);

        using (var required = await ReceiveAsync(socket, ending.Token).ConfigureAwait(false))
        {
            if (required is null || Type(required.RootElement) != "auth_required") return true;
        }

        await WriteAsync(socket, new JsonObject { ["type"] = "auth", ["access_token"] = endpoint.Token }, ending.Token)
            .ConfigureAwait(false);
        using (var answer = await ReceiveAsync(socket, ending.Token).ConfigureAwait(false))
        {
            if (answer is null) return true;
            if (Type(answer.RootElement) == "auth_invalid") return false;
            if (Type(answer.RootElement) != "auth_ok") return true;
        }

        _lastId = 0;
        // Areas and devices come first so that the first states already have them. A home may refuse one of these lists.
        var areas = await CommandAsync(socket, "config/area_registry/list", ending.Token).ConfigureAwait(false);
        var devices = await CommandAsync(socket, "config/device_registry/list", ending.Token).ConfigureAwait(false);
        var registry = await CommandAsync(socket, "config/entity_registry/list_for_display", ending.Token).ConfigureAwait(false);
        var subscription = await CommandAsync(socket, "subscribe_entities", ending.Token).ConfigureAwait(false);

        var snapshot = true;
        long pingId = 0;
        TaskCompletionSource? pong = null;
        var pinging = Task.CompletedTask;
        try
        {
            while (await ReceiveAsync(socket, ending.Token).ConfigureAwait(false) is { } message)
            {
                using (message)
                {
                    var root = message.RootElement;
                    if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("id", out var idValue)
                        || !idValue.TryGetInt64(out var id)) continue;
                    lock (_gate) _lastSeenAt = _clock.GetUtcNow();
                    switch (Type(root))
                    {
                        case "pong" when id == Interlocked.Read(ref pingId):
                            pong?.TrySetResult();
                            break;
                        case "result":
                            var success = root.TryGetProperty("success", out var flag) && flag.ValueKind == JsonValueKind.True;
                            if (id == subscription && !success) return true;
                            if (!success || !root.TryGetProperty("result", out var result)) break;
                            lock (_gate)
                            {
                                if (id == areas) _states.SetAreas(result);
                                else if (id == devices) _states.SetDevices(result);
                                else if (id == registry) _states.SetRegistry(result);
                            }

                            break;
                        case "event" when id == subscription && root.TryGetProperty("event", out var change):
                            List<HomeStateChange> changes;
                            lock (_gate)
                            {
                                // The first states of a session are not changes.
                                var silent = snapshot && _states.Count == 0;
                                var ids = _states.Apply(change, snapshot);
                                changes = silent
                                    ? []
                                    : [.. ids.Select(entity => new HomeStateChange(entity, _states.Find(entity, CutLength)))];
                            }

                            foreach (var item in changes) _publish(item);
                            if (snapshot)
                            {
                                snapshot = false;
                                ending.CancelAfter(Timeout.InfiniteTimeSpan);
                                connected();
                                Detail = null;
                                await SetStatusAsync(HomeConnectionStatus.Connected, _stopping.Token).ConfigureAwait(false);
                                _firstOutcome.TrySetResult();
                                pinging = PingAsync();
                            }

                            break;
                    }
                }
            }

            return true;
        }
        finally
        {
            await ending.CancelAsync().ConfigureAwait(false);
            await pinging.ConfigureAwait(false);
        }

        async Task PingAsync()
        {
            try
            {
                while (true)
                {
                    await Task.Delay(_home.HealthCheckInterval, ending.Token).ConfigureAwait(false);
                    var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    pong = waiting;
                    await CommandAsync(socket, "ping", ending.Token, id => Interlocked.Exchange(ref pingId, id)).ConfigureAwait(false);
                    await waiting.Task.WaitAsync(_options.PingTimeout, ending.Token).ConfigureAwait(false);
                    // New devices bring new names and areas.
                    areas = await CommandAsync(socket, "config/area_registry/list", ending.Token).ConfigureAwait(false);
                    devices = await CommandAsync(socket, "config/device_registry/list", ending.Token).ConfigureAwait(false);
                    registry = await CommandAsync(socket, "config/entity_registry/list_for_display", ending.Token).ConfigureAwait(false);
                }
            }
            catch (Exception)
            {
                // Aborting ends the reading, which reconnects.
                socket.Abort();
            }
        }
    }

    // Ids have to reach the home in increasing order, so the id is taken while holding the send lock.
    private async Task<long> CommandAsync(
        ClientWebSocket socket, string type, CancellationToken cancellationToken, Action<long>? before = null)
    {
        await _sending.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var id = ++_lastId;
            before?.Invoke(id);
            await WriteAsync(socket, new JsonObject { ["id"] = id, ["type"] = type }, cancellationToken).ConfigureAwait(false);
            return id;
        }
        finally
        {
            _sending.Release();
        }
    }

    private static Task WriteAsync(ClientWebSocket socket, JsonObject message, CancellationToken cancellationToken)
        => socket.SendAsync(
            JsonSerializer.SerializeToUtf8Bytes(message), WebSocketMessageType.Text, endOfMessage: true, cancellationToken);

    private static async Task<JsonDocument?> ReceiveAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        while (true)
        {
            var part = await socket.ReceiveAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (part.MessageType == WebSocketMessageType.Close) return null;
            if (message.Length + part.Count > MaxMessageBytes) throw new InvalidDataException("The message of the home is too large.");
            message.Write(buffer, 0, part.Count);
            if (part.EndOfMessage) return JsonDocument.Parse(message.ToArray());
        }
    }

    private static string? Type(JsonElement message)
        => message.ValueKind == JsonValueKind.Object && message.TryGetProperty("type", out var type) ? type.GetString() : null;

    private async Task SetStatusAsync(HomeConnectionStatus status, CancellationToken cancellationToken)
    {
        HomeHealth health;
        lock (_gate)
        {
            if (_status == status) return;
            _status = status;
            health = new HomeHealth(status, _lastSeenAt);
        }

        _logger.LogInformation("A home is now {Status}.", status);
        try
        {
            await _save(health, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "The health of a home could not be saved.");
        }
    }
}

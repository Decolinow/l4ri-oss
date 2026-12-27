using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Lari.AI.Core.Home.Domain;
using Lari.AI.Core.Home.Ports;
using Lari.AI.Core.Secrets.Ports;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Lari.AI.Integrations.HomeAssistant;

/// <summary>
/// The Home Assistant behind <see cref="IHomeAutomationClient"/>. Each tenant has one socket that keeps the states in memory,
/// so reading does not go to the network; while the home is away the last known states are returned and
/// <see cref="GetHealthAsync"/> says so. Actions go by REST and are never kept for later.
/// </summary>
public sealed partial class HomeAssistantClient : IHomeAutomationClient, IAsyncDisposable
{
    private readonly IHomeConnectionStore _connections;
    private readonly ISecretEncryptionService _encryption;
    private readonly HomeAssistantOptions _options;
    private readonly HomeOptions _home;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>>? _resolver;
    private readonly Dictionary<string, HomeAssistantSession> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Channel<HomeStateChange>, string> _watchers = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _disposed;

    /// <summary>Creates the client. <paramref name="resolver"/> replaces DNS (for tests).</summary>
    public HomeAssistantClient(
        IHomeConnectionStore connections,
        ISecretEncryptionService encryption,
        IOptions<HomeAssistantOptions>? options = null,
        IOptions<HomeOptions>? home = null,
        TimeProvider? clock = null,
        ILogger<HomeAssistantClient>? logger = null,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolver = null)
    {
        ArgumentNullException.ThrowIfNull(connections);
        ArgumentNullException.ThrowIfNull(encryption);
        _connections = connections;
        _encryption = encryption;
        _options = options?.Value ?? new HomeAssistantOptions();
        _home = home?.Value ?? new HomeOptions();
        _clock = clock ?? TimeProvider.System;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        _resolver = resolver;
    }

    /// <inheritdoc />
    public async ValueTask<HomeConnectionProbe> ProbeAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        // A session that is not connected is replaced, so a test tries again at once, even after a refused token.
        var session = await SessionAsync(tenantId, retry: true, cancellationToken).ConfigureAwait(false);
        if (session is null) return new HomeConnectionProbe(HomeConnectionStatus.NotConfigured);
        if (session.Endpoint is not { } endpoint)
            return new HomeConnectionProbe(session.Health.Status) { Detail = session.Detail };

        string? version;
        string? timeZone;
        TimeSpan responseTime;
        var started = Stopwatch.GetTimestamp();
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(_options.CallTimeout);
            using var api = await endpoint.SendAsync(HttpMethod.Get, "/api/", null, limit.Token).ConfigureAwait(false);
            responseTime = Stopwatch.GetElapsedTime(started);
            if (api.StatusCode == HttpStatusCode.Unauthorized)
            {
                await session.RejectAsync().ConfigureAwait(false);
                return new HomeConnectionProbe(HomeConnectionStatus.TokenRejected) { Detail = session.Detail, ResponseTime = responseTime };
            }

            using var message = api.IsSuccessStatusCode ? await ReadAsync(api, limit.Token).ConfigureAwait(false) : null;
            if ((int)api.StatusCode is >= 300 and < 400)
            {
                return new HomeConnectionProbe(HomeConnectionStatus.Unreachable)
                {
                    Detail = "The address redirects somewhere else, and Lari does not follow it. Enter the final address."
                };
            }

            if (message is null || Text(message.RootElement, "message") != "API running.")
                return new HomeConnectionProbe(HomeConnectionStatus.Unreachable) { Detail = "The address does not answer like a home." };

            using var response = await endpoint.SendAsync(HttpMethod.Get, "/api/config", null, limit.Token).ConfigureAwait(false);
            using var config = response.IsSuccessStatusCode ? await ReadAsync(response, limit.Token).ConfigureAwait(false) : null;
            version = config is null ? null : HomeNameCleaner.Clean(Text(config.RootElement, "version"), 40);
            timeZone = config is null ? null : HomeNameCleaner.Clean(Text(config.RootElement, "time_zone"), 60);
        }
        catch (Exception exception) when (IsNoAnswer(exception, cancellationToken))
        {
            return new HomeConnectionProbe(HomeConnectionStatus.Unreachable) { Detail = WhyNoAnswer(exception) };
        }

        await session.WaitFirstOutcomeAsync(_options.ConnectTimeout, cancellationToken).ConfigureAwait(false);
        var status = session.Health.Status;
        var connected = status == HomeConnectionStatus.Connected;
        return new HomeConnectionProbe(status)
        {
            Version = version,
            TimeZone = timeZone,
            ResponseTime = responseTime,
            EntityCount = connected ? session.EntityCount : null,
            Detail = connected ? null : session.Detail ?? "The home answers but the live connection did not open."
        };
    }

    /// <inheritdoc />
    public async ValueTask<HomeHealth> GetHealthAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        if (await _connections.GetAsync(tenantId, cancellationToken).ConfigureAwait(false) is not { } connection)
            return new HomeHealth(HomeConnectionStatus.NotConfigured);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return _sessions.TryGetValue(tenantId, out var session) && Matches(session, connection)
                ? session.Health
                : new HomeHealth(connection.Status, connection.LastSeenAt);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<HomeEntity>> ListEntitiesAsync(string tenantId, CancellationToken cancellationToken = default)
        => await ReadySessionAsync(tenantId, cancellationToken).ConfigureAwait(false) is { } session ? session.List() : [];

    /// <inheritdoc />
    public async ValueTask<HomeEntity?> GetEntityAsync(string tenantId, string entityId, CancellationToken cancellationToken = default)
        => (await ReadySessionAsync(tenantId, cancellationToken).ConfigureAwait(false))?.Find(entityId);

    /// <inheritdoc />
    public async ValueTask<HomeCallResult> CallAsync(string tenantId, HomeServiceCall call, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(call);
        // Both parts go into the path of the request.
        if (!HomeAssistantStates.IsEntityId(call.EntityId) || !ActionName().IsMatch(call.Action))
            return new HomeCallResult(HomeCallOutcome.Failed) { Detail = "The entity or the action is not valid." };

        var session = await ReadySessionAsync(tenantId, cancellationToken).ConfigureAwait(false);
        if (session is null) return new HomeCallResult(HomeCallOutcome.Unreachable) { Detail = "No home is connected." };
        if (session.Health.Status == HomeConnectionStatus.TokenRejected)
            return new HomeCallResult(HomeCallOutcome.TokenRejected) { Detail = session.Detail };
        if (session.Endpoint is not { } endpoint)
            return new HomeCallResult(HomeCallOutcome.Unreachable) { Detail = session.Detail };

        var repeatable = call.IsRepeatable && HomeRiskClassifier.Classify(
            call.Domain, session.Find(call.EntityId)?.DeviceClass, call.Action) != HomeRiskClass.High;
        var started = Stopwatch.GetTimestamp();
        var result = await SendCallAsync(session, endpoint, call, _options.CallTimeout, cancellationToken).ConfigureAwait(false);
        var left = _home.RetryWindow - Stopwatch.GetElapsedTime(started);
        if (result.Outcome == HomeCallOutcome.Unreachable && repeatable && left > TimeSpan.Zero)
        {
            var timeout = left < _options.CallTimeout ? left : _options.CallTimeout;
            result = await SendCallAsync(session, endpoint, call, timeout, cancellationToken).ConfigureAwait(false);
        }

        return result;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<HomeStateChange> WatchAsync(
        string tenantId, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var channel = Channel.CreateBounded<HomeStateChange>(
            new BoundedChannelOptions(1000) { FullMode = BoundedChannelFullMode.DropOldest });
        _watchers[channel] = tenantId;
        try
        {
            await SessionAsync(tenantId, retry: false, cancellationToken).ConfigureAwait(false);
            await foreach (var change in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false)) yield return change;
        }
        finally
        {
            _watchers.TryRemove(channel, out _);
        }
    }

    /// <summary>
    /// Opens the connections that are saved, closes the ones that were removed and saves the health of the others. A token the
    /// home already refused is not tried again until it changes or is tested.
    /// </summary>
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        var saved = await _connections.ListAllAsync(cancellationToken).ConfigureAwait(false);
        string[] open;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            open = [.. _sessions.Keys];
        }
        finally
        {
            _gate.Release();
        }

        foreach (var gone in open.Except(saved.Select(connection => connection.TenantId), StringComparer.Ordinal))
            await SessionAsync(gone, retry: false, cancellationToken).ConfigureAwait(false);

        foreach (var connection in saved)
        {
            if (connection.Status == HomeConnectionStatus.TokenRejected && !open.Contains(connection.TenantId, StringComparer.Ordinal))
                continue;

            try
            {
                if (await SessionAsync(connection.TenantId, retry: false, cancellationToken).ConfigureAwait(false) is not { } session)
                    continue;
                if (session.Health.Status == HomeConnectionStatus.Connected)
                    await _connections.SetHealthAsync(connection.TenantId, session.Health, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger.LogWarning(exception, "The home of a tenant could not be checked.");
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var session in _sessions.Values) await session.DisposeAsync().ConfigureAwait(false);
            _sessions.Clear();
            foreach (var watcher in _watchers.Keys) watcher.Writer.TryComplete();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<HomeAssistantSession?> ReadySessionAsync(string tenantId, CancellationToken cancellationToken)
    {
        var session = await SessionAsync(tenantId, retry: false, cancellationToken).ConfigureAwait(false);
        if (session is not null) await session.WaitFirstOutcomeAsync(_options.ReadyTimeout, cancellationToken).ConfigureAwait(false);
        return session;
    }

    // The session of the connection saved now; an old one is closed when the address or the token changed.
    private async Task<HomeAssistantSession?> SessionAsync(string tenantId, bool retry, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var connection = await _connections.GetAsync(tenantId, cancellationToken).ConfigureAwait(false);
            if (_sessions.TryGetValue(tenantId, out var current))
            {
                if (connection is not null && Matches(current, connection)
                    && !(retry && current.Health.Status != HomeConnectionStatus.Connected))
                    return current;
                _sessions.Remove(tenantId);
                await current.DisposeAsync().ConfigureAwait(false);
            }

            return connection is null ? null : _sessions[tenantId] = Open(connection);
        }
        finally
        {
            _gate.Release();
        }
    }

    private HomeAssistantSession Open(HomeConnection connection)
    {
        var tenantId = connection.TenantId;
        var session = new HomeAssistantSession(
            connection.BaseUrl, connection.Token, connection.LastSeenAt, _options, _home, _clock, _logger,
            change => Publish(tenantId, change),
            async (health, cancel) => await _connections.SetHealthAsync(tenantId, health, cancel).ConfigureAwait(false));

        string token;
        try
        {
            token = _encryption.Decrypt(connection.Token.CipherText, connection.Token.Iv);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "The saved token of a home cannot be read.");
            session.Fail(HomeConnectionStatus.TokenRejected, "The saved token cannot be read.");
            return session;
        }

        try
        {
            session.Start(new HomeAssistantEndpoint(connection.BaseUrl, token, _options.AllowLoopback, _home, _resolver));
        }
        catch (HttpRequestException exception)
        {
            session.Fail(HomeConnectionStatus.Unreachable, exception.Message);
        }

        return session;
    }

    private static bool Matches(HomeAssistantSession session, HomeConnection connection)
        => session.BaseUrl == connection.BaseUrl && session.Token == connection.Token;

    private void Publish(string tenantId, HomeStateChange change)
    {
        foreach (var (channel, tenant) in _watchers)
        {
            if (tenant == tenantId) channel.Writer.TryWrite(change);
        }
    }

    private static async Task<HomeCallResult> SendCallAsync(
        HomeAssistantSession session, HomeAssistantEndpoint endpoint, HomeServiceCall call, TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var data = new Dictionary<string, object?>(call.Data) { ["entity_id"] = call.EntityId };
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(timeout);
            using var response = await endpoint.SendAsync(
                HttpMethod.Post, $"/api/services/{call.Domain}/{call.Action}", JsonContent.Create(data), limit.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await session.RejectAsync().ConfigureAwait(false);
                return new HomeCallResult(HomeCallOutcome.TokenRejected) { Detail = session.Detail };
            }

            if (response.StatusCode is HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout)
                return new HomeCallResult(HomeCallOutcome.Unreachable) { Detail = "The home is not available." };
            if (!response.IsSuccessStatusCode)
                return new HomeCallResult(HomeCallOutcome.Failed) { Detail = $"The home answered {(int)response.StatusCode}." };

            return new HomeCallResult(HomeCallOutcome.Succeeded)
            {
                StateAfter = await StateAfterAsync(response, call.EntityId, limit.Token).ConfigureAwait(false)
                             ?? session.Find(call.EntityId)?.State
            };
        }
        catch (Exception exception) when (IsNoAnswer(exception, cancellationToken))
        {
            return new HomeCallResult(HomeCallOutcome.Unreachable) { Detail = "The home did not answer; the action may not have run." };
        }
    }

    // The action was accepted: an answer that cannot be read does not turn it into a failure.
    private static async Task<string?> StateAfterAsync(HttpResponseMessage response, string entityId, CancellationToken cancellationToken)
    {
        try
        {
            using var changed = await ReadAsync(response, cancellationToken).ConfigureAwait(false);
            if (changed.RootElement.ValueKind != JsonValueKind.Array) return null;
            foreach (var state in changed.RootElement.EnumerateArray())
            {
                if (Text(state, "entity_id") == entityId) return HomeNameCleaner.Clean(Text(state, "state"), 255);
            }

            return null;
        }
        catch (Exception exception) when (exception is JsonException or HttpRequestException or IOException or OperationCanceledException)
        {
            return null;
        }
    }

    private static async Task<JsonDocument> ReadAsync(HttpResponseMessage response, CancellationToken cancellationToken)
        => JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false));

    private static string? Text(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    // What the person can check, never the text of the exception.
    private static string WhyNoAnswer(Exception exception)
    {
        for (var cause = exception; cause is not null; cause = cause.InnerException)
        {
            switch (cause)
            {
                case JsonException:
                    return "The address does not answer like a home.";
                case System.Security.Authentication.AuthenticationException:
                    return "The https certificate of this address is not trusted.";
                case System.Net.Sockets.SocketException { SocketErrorCode: System.Net.Sockets.SocketError.ConnectionRefused }:
                    return "Nothing answers on this port. Check the port (Home Assistant uses 8123).";
            }
        }

        return "The address did not answer. Check the IP address, the port and that Home Assistant is on.";
    }

    private static bool IsNoAnswer(Exception exception, CancellationToken cancellationToken)
        => exception is HttpRequestException or IOException or JsonException
           || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested);

    [GeneratedRegex(@"^[a-z0-9_]{1,128}\z")]
    private static partial Regex ActionName();
}

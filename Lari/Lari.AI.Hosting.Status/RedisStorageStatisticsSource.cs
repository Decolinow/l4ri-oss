using System.Diagnostics;
using System.Globalization;
using Lari.AI.Core.Status.Domain;
using Lari.AI.Core.Status.Ports;
using StackExchange.Redis;

namespace Lari.AI.Hosting.Status;

/// <summary>
/// The Redis card of the Storage and health view (host scope only): memory in use against <c>maxmemory</c> (the bundled Redis is 64 mb
/// with <c>noeviction</c>), the key count, evicted keys and uptime, read from <c>INFO</c>. Memory over the amber threshold of the host
/// (80 percent by default) turns the card amber and a full memory red; a Redis without <c>maxmemory</c> has no limit and no colour from it.
/// </summary>
internal sealed class RedisStorageStatisticsSource(Func<CancellationToken, Task<IReadOnlyDictionary<string, string>>> info, IDisposable? owned = null) : IStorageStatisticsSource, IDisposable
{
    public string Key => "redis";

    public string DisplayName => "Redis";

    /// <inheritdoc />
    public void Dispose() => owned?.Dispose();

    /// <summary>
    /// The source that reads <c>INFO</c> through its own dedicated connection. StackExchange.Redis refuses <c>INFO</c> (by command name, also
    /// through <c>ExecuteAsync</c>) on a connection without <c>AllowAdmin</c>, and the shared multiplexer of the host must not get it (it would
    /// allow <c>FLUSHALL</c> and the like from application code). The dedicated connection is built from the same connection string, created
    /// on first use off the calling thread, used for <c>INFO</c> only and disposed with the source.
    /// </summary>
    internal static RedisStorageStatisticsSource FromConnectionString(string connectionString)
        => FromConnector(connectionString, options => ConnectionMultiplexer.ConnectAsync(options).ContinueWith(
            task => (IConnectionMultiplexer)task.Result, TaskScheduler.Default));

    /// <summary>The source over a connector (the seam of the tests): it receives the options of the dedicated, admin-enabled connection.</summary>
    internal static RedisStorageStatisticsSource FromConnector(string connectionString, Func<ConfigurationOptions, Task<IConnectionMultiplexer>> connect)
    {
        var reader = new AdminInfoReader(connectionString, connect);
        return new RedisStorageStatisticsSource(reader.ReadAsync, reader);
    }

    /// <summary>Owns the lazily created admin connection; a failed attempt is not kept, so the next collection tries again.</summary>
    private sealed class AdminInfoReader(string connectionString, Func<ConfigurationOptions, Task<IConnectionMultiplexer>> connect) : IDisposable
    {
        private readonly object _gate = new();
        private Task<IConnectionMultiplexer>? _connection;
        private bool _disposed;

        public async Task<IReadOnlyDictionary<string, string>> ReadAsync(CancellationToken cancellationToken)
        {
            var pending = Connection();
            try
            {
                var multiplexer = await pending.WaitAsync(cancellationToken);
                var servers = multiplexer.GetEndPoints().Select(endpoint => multiplexer.GetServer(endpoint)).ToArray();
                var server = servers.FirstOrDefault(candidate => !candidate.IsReplica && candidate.IsConnected)
                    ?? servers.FirstOrDefault(candidate => candidate.IsConnected)
                    ?? servers.FirstOrDefault()
                    ?? throw new InvalidOperationException("The Redis connection has no endpoint.");
                var text = await server.InfoRawAsync().WaitAsync(cancellationToken);
                return ParseInfo(text ?? string.Empty);
            }
            catch (Exception) when (pending.IsFaulted)
            {
                Forget(pending);
                throw;
            }
        }

        private Task<IConnectionMultiplexer> Connection()
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                // Connecting blocks, so it runs off the calling thread.
                return _connection ??= Task.Run(() =>
                {
                    var options = ConfigurationOptions.Parse(connectionString);
                    options.AllowAdmin = true;
                    options.AbortOnConnectFail = false;
                    return connect(options);
                });
            }
        }

        private void Forget(Task<IConnectionMultiplexer> failed)
        {
            lock (_gate)
            {
                if (ReferenceEquals(_connection, failed))
                {
                    _connection = null;
                }
            }
        }

        public void Dispose()
        {
            Task<IConnectionMultiplexer>? connection;
            lock (_gate)
            {
                _disposed = true;
                connection = _connection;
                _connection = null;
            }

            if (connection is { IsCompletedSuccessfully: true })
            {
                connection.Result.Dispose();
            }
        }
    }

    /// <summary>The <c>key:value</c> lines of an <c>INFO</c> reply; the <c>#</c> section headers and blank lines are skipped, the first of a repeated key wins.</summary>
    internal static IReadOnlyDictionary<string, string> ParseInfo(string text)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.Trim();
            var colon = trimmed.IndexOf(':');
            if (trimmed.Length == 0 || trimmed[0] == '#' || colon <= 0)
            {
                continue;
            }

            fields.TryAdd(trimmed[..colon], trimmed[(colon + 1)..]);
        }

        return fields;
    }

    public async ValueTask<StorageSourceStatistics> CollectAsync(StorageStatisticsContext context, CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        if (!context.IncludeHost)
        {
            return new StorageSourceStatistics(Key, DisplayName, StorageSourceState.Ok, StatusSeverity.Ok, [], null, [], null, 0);
        }

        try
        {
            return Map(await info(cancellationToken), context.Thresholds, clock.ElapsedMilliseconds);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The type only: the message of the client can name the server or echo parts of the connection string.
            return StorageSourceStatistics.Without(
                Key, DisplayName, StorageSourceState.Unavailable,
                $"Redis INFO could not be read ({exception.GetType().Name}).", StatusSeverity.Red, clock.ElapsedMilliseconds);
        }
    }

    /// <summary>The <c>INFO</c> fields as a card. A field the server does not return is left out.</summary>
    internal static StorageSourceStatistics Map(IReadOnlyDictionary<string, string> info, StatusThresholds thresholds, long durationMs)
    {
        var totals = new List<StorageMetric>();
        var used = Number(info, "used_memory");
        var max = Number(info, "maxmemory");
        if (used is not null)
        {
            totals.Add(new StorageMetric("usedMemory", "Memory in use", used.Value, StorageUnit.Bytes, StatusScope.Host));
        }

        // An empty keyspace has no line at all, so no line means no keys.
        totals.Add(new StorageMetric("keys", "Keys", Keys(info) ?? 0, StorageUnit.Count, StatusScope.Host));

        if (Number(info, "evicted_keys") is { } evicted)
        {
            totals.Add(new StorageMetric("evictedKeys", "Evicted keys", evicted, StorageUnit.Count, StatusScope.Host));
        }

        if (Number(info, "uptime_in_seconds") is { } uptime)
        {
            totals.Add(new StorageMetric("uptimeSeconds", "Uptime (seconds)", uptime, StorageUnit.Count, StatusScope.Host));
        }

        StorageLimit? limit = null;
        var severity = StatusSeverity.Ok;
        string? note = "No maxmemory is set: memory has no limit.";
        if (used is not null && max is > 0)
        {
            limit = new StorageLimit("Memory against maxmemory", used.Value, max.Value, StorageUnit.Bytes);
            note = null;
            var percent = used.Value * 100d / max.Value;
            severity = percent >= 100d ? StatusSeverity.Red : percent > thresholds.RedisMemoryAmberPercent ? StatusSeverity.Amber : StatusSeverity.Ok;
        }

        return new StorageSourceStatistics("redis", "Redis", StorageSourceState.Ok, severity, totals, limit, [], note, durationMs);
    }

    private static double? Number(IReadOnlyDictionary<string, string> info, string key)
        => info.TryGetValue(key, out var text) && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;

    /// <summary>The keys of every database from the <c>keyspace</c> lines (<c>db0:keys=12,expires=0</c>).</summary>
    private static double? Keys(IReadOnlyDictionary<string, string> info)
    {
        double? total = null;
        foreach (var (name, value) in info)
        {
            if (!name.StartsWith("db", StringComparison.Ordinal) || !int.TryParse(name.AsSpan(2), out _))
            {
                continue;
            }

            foreach (var part in value.Split(','))
            {
                var pair = part.Split('=', 2);
                if (pair.Length == 2 && pair[0] == "keys" && double.TryParse(pair[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var keys))
                {
                    total = (total ?? 0) + keys;
                }
            }
        }

        return total;
    }
}

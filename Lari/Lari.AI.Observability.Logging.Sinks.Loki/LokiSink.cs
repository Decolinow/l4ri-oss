using System.Diagnostics.Metrics;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using Serilog.Core;
using Serilog.Events;

namespace Lari.AI.Observability.Logging.Sinks.Loki;

/// <summary>Optional collaborators of <see cref="LokiSink"/>; every member has a production default.</summary>
public sealed class LokiSinkDependencies
{
    /// <summary>HTTP handler to use instead of the default one (the sink disposes it). When set, the TLS option is not applied.</summary>
    public HttpMessageHandler? Handler { get; set; }

    /// <summary>Resolver of the secrets named in the options; defaults to environment variables.</summary>
    public ILokiSecretResolver? Secrets { get; set; }

    /// <summary>Destination of the sink's own diagnostics; defaults to the console, rate limited.</summary>
    public ILokiDiagnostics? Diagnostics { get; set; }

    /// <summary>Clock of the sink; defaults to the system clock.</summary>
    public TimeProvider? TimeProvider { get; set; }

    /// <summary>Meter for the self-metrics; defaults to a meter named <see cref="LokiSinkMetrics.MeterName"/>.</summary>
    public Meter? Meter { get; set; }
}

/// <summary>
/// Serilog sink that pushes events to Loki. <see cref="Emit"/> formats the
/// event, adds it to a bounded queue and returns; it never waits for the
/// network and never throws. One background loop batches by events, bytes and
/// wait time and pushes through the batch sender (gzip, retry with backoff,
/// optional authentication). A full queue drops by policy and counts the drop.
/// The sink never logs through itself: its own problems go to the console,
/// rate limited, and events produced while it is pushing are ignored.
/// </summary>
public sealed class LokiSink : ILogEventSink, IDisposable
{
    internal const string ShutdownReason = "shutdown";
    internal const string FormatErrorReason = "format_error";
    internal const string RecursionReason = "recursion";
    private const string OwnNamespace = "Lari.AI.Observability.Logging.Sinks.Loki";

    // True inside the push loop, so anything logged by code the sink calls cannot re-enter it.
    private static readonly AsyncLocal<bool> InsidePush = new();

    private readonly LokiSinkOptions _options;
    private readonly LokiEntryFactory _factory;
    private readonly ILokiBatchSender _sender;
    private readonly TimeProvider _time;
    private readonly LokiSinkMetrics _metrics;
    private readonly bool _ownsMetrics;
    private readonly HttpClient? _ownedClient;
    private readonly Channel<LokiEntry> _channel;
    private readonly ChannelWriter<LokiEntry> _writer;
    private readonly ChannelReader<LokiEntry> _reader;
    private readonly CancellationTokenSource _abort = new();
    private Task _loop = Task.CompletedTask;
    private readonly object _reserveGate = new();
    private long _queuedBytes;
    private long _queuedEvents;
    private int _disposed;

    /// <summary>
    /// Creates the sink. Throws <see cref="InvalidOperationException"/> when a secret named in
    /// the options cannot be resolved; use <see cref="TryCreate"/> to get a diagnostic instead.
    /// </summary>
    public LokiSink(LokiSinkOptions options, LokiSinkDependencies? dependencies = null)
        : this(options, Compose(options, dependencies ?? new LokiSinkDependencies(), out var problem) ?? throw new InvalidOperationException(problem))
    {
    }

    /// <summary>
    /// Creates the sink, or reports the reason through the diagnostics and returns null when it
    /// cannot start (for example a missing secret). Never throws for secret problems.
    /// </summary>
    public static LokiSink? TryCreate(LokiSinkOptions options, LokiSinkDependencies? dependencies = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        dependencies ??= new LokiSinkDependencies();
        var composition = Compose(options, dependencies, out var problem);
        if (composition is null)
        {
            (dependencies.Diagnostics ?? new ConsoleLokiDiagnostics()).Warn("startup", problem!);
            return null;
        }

        return new LokiSink(options, composition);
    }

    // Test seam: a sink over an explicit sender, without HTTP.
    internal LokiSink(LokiSinkOptions options, ILokiBatchSender sender, TimeProvider time, LokiSinkMetrics? metrics)
        : this(options, new Composition(sender, time, metrics, null, new Box()))
    {
    }

    private LokiSink(LokiSinkOptions options, Composition composition)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();

        _options = options;
        _sender = composition.Sender;
        _time = composition.Time;
        _ownedClient = composition.Client;
        _factory = new LokiEntryFactory(options);
        _ownsMetrics = composition.OwnsMetrics || composition.Metrics is null;
        _metrics = composition.Metrics ?? new LokiSinkMetrics(() => Interlocked.Read(ref _queuedEvents));
        composition.Box.Sink = this;

        _channel = Channel.CreateUnbounded<LokiEntry>(
            new UnboundedChannelOptions { SingleReader = false, SingleWriter = false, AllowSynchronousContinuations = false });
        _writer = _channel.Writer;
        _reader = _channel.Reader;
        _loop = Task.Run(RunAsync);
    }

    internal LokiSinkMetrics Metrics => _metrics;

    internal long QueuedEvents => Interlocked.Read(ref _queuedEvents);

    internal long QueuedBytes => Interlocked.Read(ref _queuedBytes);

    private sealed class Box
    {
        internal LokiSink? Sink;
    }

    private sealed record Composition(
        ILokiBatchSender Sender,
        TimeProvider Time,
        LokiSinkMetrics? Metrics,
        HttpClient? Client,
        Box Box,
        bool OwnsMetrics = false);

    private static Composition? Compose(LokiSinkOptions options, LokiSinkDependencies dependencies, out string? problem)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        problem = null;

        var time = dependencies.TimeProvider ?? TimeProvider.System;
        var diagnostics = new RateLimitedDiagnostics(dependencies.Diagnostics ?? new ConsoleLokiDiagnostics(), time);
        var secrets = dependencies.Secrets ?? new ConfigurationSecretResolver();

        var authorization = ResolveAuthorization(options, secrets, out problem);
        if (problem is not null) return null;

        HttpMessageHandler handler;
        if (dependencies.Handler is not null)
        {
            handler = dependencies.Handler;
        }
        else
        {
            var sockets = new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) };
            if (options.TlsCaSecretName is { } caName)
            {
                var bundle = secrets.Resolve(caName);
                if (string.IsNullOrWhiteSpace(bundle))
                {
                    sockets.Dispose();
                    problem = $"The secret named by {LokiSinkOptions.SectionName}:Tls:CaSecretName is not available; the Loki sink is disabled.";
                    return null;
                }

                try
                {
                    sockets.SslOptions.RemoteCertificateValidationCallback = LokiTls.CreateValidator(LokiTls.ParseBundle(bundle));
                }
                catch (Exception ex) when (ex is FormatException or System.Security.Cryptography.CryptographicException or ArgumentException)
                {
                    sockets.Dispose();
                    problem = $"The secret named by {LokiSinkOptions.SectionName}:Tls:CaSecretName is not a valid PEM certificate bundle; the Loki sink is disabled.";
                    return null;
                }
            }

            handler = sockets;
        }

        var client = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        var box = new Box();
        var metrics = new LokiSinkMetrics(
            () => box.Sink?.QueuedEvents ?? 0,
            dependencies.Meter);
        var http = new LokiHttpSender(client, options, authorization);
        var sender = new LokiRetryingSender(http, options, time, metrics.Retried, diagnostics);
        return new Composition(sender, time, metrics, client, box, OwnsMetrics: true);
    }

    private static AuthenticationHeaderValue? ResolveAuthorization(LokiSinkOptions options, ILokiSecretResolver secrets, out string? problem)
    {
        problem = null;
        if (options.AuthScheme == LokiAuthScheme.None) return null;

        var name = options.AuthSecretName!;
        var value = secrets.Resolve(name);
        if (string.IsNullOrEmpty(value))
        {
            problem = $"The secret named by {LokiSinkOptions.SectionName}:Auth:SecretName is not available; the Loki sink is disabled.";
            return null;
        }

        if (options.AuthScheme == LokiAuthScheme.Bearer) return new AuthenticationHeaderValue("Bearer", value.Trim());

        if (!value.Contains(':'))
        {
            problem = $"The secret named by {LokiSinkOptions.SectionName}:Auth:SecretName must hold 'user:password' for basic authentication; the Loki sink is disabled.";
            return null;
        }

        return new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(value)));
    }

    /// <summary>
    /// Queues the event for a push. An event emitted while the sink is pushing, or by the sink itself, is dropped so it cannot log through itself.
    /// </summary>
    public void Emit(LogEvent logEvent)
    {
        if (logEvent is null) return;

        if (InsidePush.Value || IsOwnEvent(logEvent))
        {
            _metrics.Dropped(1, RecursionReason);
            return;
        }

        LokiEntry entry;
        try
        {
            entry = _factory.Create(logEvent);
        }
        catch (Exception)
        {
            _metrics.Dropped(1, FormatErrorReason);
            return;
        }

        Enqueue(entry);
    }

    private static bool IsOwnEvent(LogEvent logEvent) =>
        logEvent.Properties.TryGetValue("SourceContext", out var context)
        && context is ScalarValue { Value: string text }
        && text.StartsWith(OwnNamespace, StringComparison.Ordinal);

    private void Enqueue(LokiEntry entry)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            _metrics.Dropped(1, ShutdownReason);
            return;
        }

        if (entry.ApproximateBytes > _options.QueueMaxBytes)
        {
            _metrics.Dropped(1, LokiDropReason.TooLarge);
            return;
        }

        // The channel itself is unbounded so flush markers never compete with events for room;
        // the bounds of the queue are enforced here, atomically, on events and on bytes.
        if (_options.DropPolicy == LokiDropPolicy.DropNewest)
        {
            // Check and reserve under one lock so the counters (and the queue_depth gauge) never read above the cap,
            // not even for a moment. Releases stay lock free: they only lower the counters.
            lock (_reserveGate)
            {
                if (Interlocked.Read(ref _queuedEvents) + 1 > _options.QueueMaxEvents
                    || Interlocked.Read(ref _queuedBytes) + entry.ApproximateBytes > _options.QueueMaxBytes)
                {
                    _metrics.Dropped(1, LokiDropReason.QueueFull);
                    return;
                }

                Interlocked.Increment(ref _queuedEvents);
                Interlocked.Add(ref _queuedBytes, entry.ApproximateBytes);
            }
        }
        else
        {
            Interlocked.Increment(ref _queuedEvents);
            Interlocked.Add(ref _queuedBytes, entry.ApproximateBytes);
        }

        if (!_writer.TryWrite(entry))
        {
            Release(entry);
            _metrics.Dropped(1, LokiDropReason.QueueFull);
            return;
        }

        if (_options.DropPolicy == LokiDropPolicy.DropOldest)
        {
            while ((Interlocked.Read(ref _queuedEvents) > _options.QueueMaxEvents
                    || Interlocked.Read(ref _queuedBytes) > _options.QueueMaxBytes)
                   && _reader.TryRead(out var oldest))
            {
                Discarded(oldest);
            }
        }
    }

    private void Discarded(LokiEntry entry)
    {
        if (entry.FlushMarker is not null)
        {
            entry.FlushMarker.TrySetResult();
            return;
        }

        Release(entry);
        _metrics.Dropped(1, LokiDropReason.QueueFull);
    }

    private void Release(LokiEntry entry)
    {
        Interlocked.Add(ref _queuedBytes, -entry.ApproximateBytes);
        Interlocked.Decrement(ref _queuedEvents);
    }

    /// <summary>Completes when every event queued before the call was pushed or dropped.</summary>
    internal async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        var marker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await _writer.WriteAsync(LokiEntry.Flush(marker), cancellationToken).ConfigureAwait(false);
        await marker.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task RunAsync()
    {
        InsidePush.Value = true;
        var token = _abort.Token;
        var batch = new List<LokiEntry>();
        var flushes = new List<TaskCompletionSource>();

        try
        {
            while (await _reader.WaitToReadAsync(token).ConfigureAwait(false))
            {
                batch.Clear();
                flushes.Clear();
                long bytes = 0;

                using var batchWindow = CancellationTokenSource.CreateLinkedTokenSource(token);
                ITimer? timer = null;
                try
                {
                    // Once the shutdown deadline has aborted the loop it takes nothing more off the queue: what is still queued
                    // is counted by Dispose, and an event that both counted would be reported twice.
                    while (batch.Count < _options.BatchMaxEvents && bytes < _options.BatchMaxBytes && !token.IsCancellationRequested)
                    {
                        if (_reader.TryRead(out var entry))
                        {
                            if (entry.FlushMarker is not null)
                            {
                                flushes.Add(entry.FlushMarker);
                                break;
                            }

                            Release(entry);
                            batch.Add(entry);
                            bytes += entry.ApproximateBytes;
                            timer ??= _time.CreateTimer(
                                static state => ((CancellationTokenSource)state!).Cancel(),
                                batchWindow,
                                _options.BatchMaxWait,
                                Timeout.InfiniteTimeSpan);
                            continue;
                        }

                        if (batch.Count == 0) break;

                        try
                        {
                            if (!await _reader.WaitToReadAsync(batchWindow.Token).ConfigureAwait(false)) break;
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested)
                        {
                            // Aborted while a batch was being collected: those events left the queue and are not sent.
                            if (batch.Count > 0) _metrics.Dropped(batch.Count, ShutdownReason);
                            throw;
                        }
                        catch (OperationCanceledException) when (!token.IsCancellationRequested)
                        {
                            break;
                        }
                    }
                }
                finally
                {
                    timer?.Dispose();
                }

                if (batch.Count > 0) await SendBatchAsync(batch, token).ConfigureAwait(false);
                foreach (var flush in flushes) flush.TrySetResult();
            }
        }
        catch (OperationCanceledException)
        {
            // Shutdown deadline reached: whatever is still queued is counted in Dispose.
        }
    }

    private async Task SendBatchAsync(List<LokiEntry> batch, CancellationToken token)
    {
        var started = _time.GetTimestamp();
        PushResult result;
        try
        {
            var body = LokiPushBody.Build(batch);
            result = await _sender.SendAsync(body, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _metrics.Dropped(batch.Count, ShutdownReason);
            throw;
        }
        catch (Exception)
        {
            result = new PushResult(PushOutcome.Rejected);
        }

        switch (result.Outcome)
        {
            case PushOutcome.Success:
                _metrics.Sent(batch.Count);
                break;
            case PushOutcome.Retryable:
                _metrics.Dropped(batch.Count, LokiDropReason.RetriesExhausted);
                break;
            default:
                _metrics.Dropped(batch.Count, LokiDropReason.Rejected);
                break;
        }

        _metrics.BatchCompleted(_time.GetElapsedTime(started));
    }

    /// <summary>Stops accepting events, flushes within <see cref="LokiSinkOptions.ShutdownTimeout"/> and releases resources.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        // The wait runs on a pool thread so a caller with a synchronization context cannot stall the shutdown.
        Task.Run(DisposeCore).GetAwaiter().GetResult();
    }

    private void DisposeCore()
    {
        _writer.TryComplete();
        try
        {
            var deadline = Task.Delay(_options.ShutdownTimeout, _time);
            if (Task.WhenAny(_loop, deadline).GetAwaiter().GetResult() != _loop)
            {
                _abort.Cancel();
                try
                {
                    _loop.Wait(TimeSpan.FromSeconds(1));
                }
                catch (AggregateException)
                {
                    // The loop was cancelled by the deadline.
                }
            }
        }
        finally
        {
            var left = Interlocked.Exchange(ref _queuedEvents, 0);
            if (left > 0) _metrics.Dropped(left, ShutdownReason);

            _abort.Dispose();
            _ownedClient?.Dispose();
            if (_ownsMetrics) _metrics.Dispose();
        }
    }
}

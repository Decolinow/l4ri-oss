using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Runtime.Agents.Execution;
using Microsoft.Extensions.Configuration;
using System.Collections.Concurrent;
using System.Diagnostics;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lari.AI.Runtime.Agents.Application;

/// <summary>Settings of the <see cref="DefaultHookService"/>.</summary>
public sealed class HookServiceOptions
{
    /// <summary>
    /// Reads <see cref="QueueHooks"/>, <see cref="QueueCapacity"/> and <see cref="QueueTenantShare"/> from <c>Runtime:Hooks</c>; a key
    /// that is not set keeps its default.
    /// </summary>
    public static HookServiceOptions FromConfiguration(IConfiguration? configuration)
    {
        var options = new HookServiceOptions();
        if (configuration?.GetSection(HookAuthoringOptions.SectionName) is not { } section)
        {
            return options;
        }

        options.QueueHooks = section.GetValue(nameof(QueueHooks), options.QueueHooks);
        options.QueueCapacity = section.GetValue(nameof(QueueCapacity), options.QueueCapacity);
        options.QueueTenantShare = section.GetValue<int?>(nameof(QueueTenantShare));
        return options;
    }

    /// <summary>
    /// The longest one hook may run when it sets no <see cref="AgentHookDefinition.Timeout"/>; <c>null</c> leaves a waited hook bound only
    /// by the time limit of the whole pass that the runtime sets. A queued hook falls back to <see cref="QueuedHookTimeout"/>.
    /// </summary>
    public TimeSpan? DefaultHookTimeout { get; set; }

    /// <summary>
    /// Whether hooks that do not say (<see cref="AgentHookDefinition.Queued"/> is <c>null</c>) go to the queue and are not waited for.
    /// Defaults to <c>false</c>: the run waits, as it always did.
    /// </summary>
    public bool QueueHooks { get; set; }

    /// <summary>The most hooks the queue holds; a hook that arrives when it is full is dropped, logged and counted. Defaults to 1000.</summary>
    public int QueueCapacity { get; set; } = 1000;

    /// <summary>
    /// The most hooks one tenant may hold in the queue at once, so that a tenant with many slow hooks cannot fill the queue and make the
    /// hooks of the others wait or be dropped. A hook that arrives when its tenant's share is full is dropped, logged and counted like a
    /// hook that arrives at a full queue. <c>null</c> (the default) is a quarter of <see cref="QueueCapacity"/>, at least 1 (250 of 1000);
    /// a value above the capacity is the capacity. Must be at least 1.
    /// </summary>
    public int? QueueTenantShare { get; set; }

    /// <summary>The longest a queued hook runs when neither it nor <see cref="DefaultHookTimeout"/> sets a limit. Defaults to 30 seconds.</summary>
    public TimeSpan QueuedHookTimeout { get; set; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// Runs the global hooks and the agent's own hooks for each run event. A hook with a <c>Condition</c> runs only
/// when the condition (see <see cref="HookConditionEvaluator"/>) matches the event; an empty condition matches
/// every event of the hook's type. A condition that does not parse fails closed: the hook is skipped and a warning
/// is logged, other hooks and the run are unaffected.
/// </summary>
public sealed class DefaultHookService : IHookService, IAsyncDisposable, IDisposable
{
    private const int MaxCachedConditions = 256;
    private const int MaxErrorSummaryLength = 200;
    private const string HookOutcomeCompleted = "completed";
    private const string HookOutcomeFailed = "failed";
    private const string HookOutcomeCancelled = "cancelled";
    private const string HookOutcomeTimeout = "timeout";

    private readonly List<AgentHookDefinition> _globalHooks = new();
    private readonly IHookExecutor _executor;
    private readonly ILogger<DefaultHookService> _logger;
    private readonly ConcurrentDictionary<string, ParsedCondition> _conditions = new(StringComparer.Ordinal);
    private readonly HookServiceOptions _options;
    private readonly int _tenantShare;
    private readonly object _queueGate = new();
    private readonly Dictionary<string, Queue<QueuedHook>> _tenantQueues = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _tenantRing = new();
    private readonly SemaphoreSlim _available = new(0);
    private int _queuedTotal;
    private bool _stopped;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly object _workerLock = new();
    private Task? _worker;
    private int _pending;
    private int _disposed;

    /// <summary>Creates the service that runs hooks with the executor.</summary>
    public DefaultHookService(IHookExecutor executor, ILogger<DefaultHookService>? logger = null, HookServiceOptions? options = null)
    {
        _executor = executor;
        _logger = logger ?? NullLogger<DefaultHookService>.Instance;
        _options = options ?? new HookServiceOptions();
        if (_options.QueueCapacity < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), _options.QueueCapacity, "QueueCapacity must be at least 1.");
        }

        if (_options.QueueTenantShare is < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), _options.QueueTenantShare, "QueueTenantShare must be at least 1.");
        }

        _tenantShare = Math.Min(_options.QueueCapacity, _options.QueueTenantShare ?? Math.Max(1, _options.QueueCapacity / 4));
    }

    /// <summary>The hooks that are queued or running in the queue and have not finished.</summary>
    public int PendingQueuedHooks => Volatile.Read(ref _pending);

    /// <summary>Waits until the queue is empty and its last hook has finished, for a host that shuts down and for tests.</summary>
    public async Task WaitForQueuedHooksAsync(CancellationToken cancellationToken = default)
    {
        while (Volatile.Read(ref _pending) > 0)
        {
            await Task.Delay(5, cancellationToken);
        }
    }

    /// <summary>Stops the queue like <see cref="DisposeAsync"/>, for a container that disposes synchronously.</summary>
    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    /// <summary>Stops the queue: the hooks still waiting are dropped and the one running is cancelled.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        lock (_queueGate)
        {
            _stopped = true;
        }

        await _shutdown.CancelAsync();
        if (_worker is { } worker)
        {
            try
            {
                await worker;
            }
            catch (OperationCanceledException)
            {
                // Stopped on purpose.
            }
        }

        _shutdown.Dispose();
        _available.Dispose();
    }

    /// <exception cref="ArgumentException">The hook's condition is not valid.</exception>
    public void RegisterGlobalHook(AgentHookDefinition hook)
    {
        ArgumentNullException.ThrowIfNull(hook);
        if (HookConditionEvaluator.Validate(hook.Condition) is { } error)
        {
            throw new ArgumentException($"Hook '{hook.Name}' has an invalid condition. {error}", nameof(hook));
        }

        _globalHooks.Add(hook);
    }

    /// <inheritdoc />
    public Task ProcessEventAsync(AgentExecutionContext context, AgentRunEvent @event, CancellationToken cancellationToken = default)
        => ProcessEventAsync(context, @event, null, cancellationToken);

    /// <inheritdoc />
    public async Task ProcessEventAsync(
        AgentExecutionContext context,
        AgentRunEvent @event,
        IHookRunEventSink? sink,
        CancellationToken cancellationToken = default)
    {
        // The events that report a hook never run hooks: a hook must not be able to trigger itself through its own events.
        if (IsHookEvent(@event.Type))
        {
            return;
        }

        // 1. Process Global Hooks
        foreach (var hook in _globalHooks.Where(h => h.IsEnabled && h.EventType == @event.Type))
        {
            if (EvaluateCondition(hook, @event))
            {
                await RunOrQueueAsync(hook, "global", context, @event, sink, cancellationToken);
            }
        }

        // 2. Process Agent-specific Hooks
        foreach (var hook in context.Agent.Hooks.Where(h => h.IsEnabled && h.EventType == @event.Type))
        {
            if (EvaluateCondition(hook, @event))
            {
                await RunOrQueueAsync(hook, "agent", context, @event, sink, cancellationToken);
            }
        }
    }

    private Task RunOrQueueAsync(
        AgentHookDefinition hook,
        string scope,
        AgentExecutionContext context,
        AgentRunEvent @event,
        IHookRunEventSink? sink,
        CancellationToken cancellationToken)
    {
        if (!(hook.Queued ?? _options.QueueHooks))
        {
            return ExecuteHookAsync(hook, scope, context, @event, sink, hook.Timeout ?? _options.DefaultHookTimeout, cancellationToken);
        }

        // The run does not wait for a queued hook: it is written to the queue and the pass goes on. A full queue, or a tenant that
        // holds its whole share, drops the hook rather than slowing the run, and says so.
        Interlocked.Increment(ref _pending);
        var tenant = context.Request.TenantId ?? string.Empty;
        var refusal = TryEnqueue(tenant, new QueuedHook(hook, scope, context, @event, sink));
        if (refusal is not null)
        {
            Interlocked.Decrement(ref _pending);
            LariDiagnostics.RecordHookExecution("dropped", hook.Action.Type.ToString());
            _logger.LogWarning(
                "Hook {HookName} was dropped for event {EventType}: {Reason} ({Capacity} hooks, {TenantShare} per tenant).",
                hook.Name,
                @event.Type,
                refusal,
                _options.QueueCapacity,
                _tenantShare);
            return Task.CompletedTask;
        }

        EnsureWorker();
        return Task.CompletedTask;
    }

    // Returns null when the hook was queued, else why it was not.
    private string? TryEnqueue(string tenant, QueuedHook item)
    {
        lock (_queueGate)
        {
            if (_stopped)
            {
                return "the hook queue is stopped";
            }

            if (_queuedTotal >= _options.QueueCapacity)
            {
                return "the hook queue is full";
            }

            if (!_tenantQueues.TryGetValue(tenant, out var queue))
            {
                queue = new Queue<QueuedHook>();
                _tenantQueues[tenant] = queue;
                _tenantRing.Enqueue(tenant);
            }
            else if (queue.Count >= _tenantShare)
            {
                return "the tenant's share of the hook queue is full";
            }

            queue.Enqueue(item);
            _queuedTotal++;
        }

        _available.Release();
        return null;
    }

    // Takes the next hook, one tenant after the other, so that a tenant with a long backlog does not run all of it before another
    // tenant's first hook.
    private QueuedHook? TryDequeue()
    {
        lock (_queueGate)
        {
            if (_tenantRing.Count == 0)
            {
                return null;
            }

            var tenant = _tenantRing.Dequeue();
            var queue = _tenantQueues[tenant];
            var item = queue.Dequeue();
            _queuedTotal--;
            if (queue.Count > 0)
            {
                _tenantRing.Enqueue(tenant);
            }
            else
            {
                _tenantQueues.Remove(tenant);
            }

            return item;
        }
    }

    private void EnsureWorker()
    {
        if (_worker is not null)
        {
            return;
        }

        lock (_workerLock)
        {
            _worker ??= Task.Run(() => DrainQueueAsync(_shutdown.Token));
        }
    }

    private async Task DrainQueueAsync(CancellationToken stopping)
    {
        try
        {
            while (true)
            {
                await _available.WaitAsync(stopping);
                if (TryDequeue() is not { } queued)
                {
                    continue;
                }

                try
                {
                    var limit = queued.Hook.Timeout ?? _options.DefaultHookTimeout ?? _options.QueuedHookTimeout;
                    await ExecuteHookAsync(queued.Hook, queued.Scope, queued.Context, queued.Event, queued.Sink, limit, stopping);
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception)
                {
                    _logger.LogWarning(exception, "Queued hook {HookName} failed.", queued.Hook.Name);
                }
                finally
                {
                    Interlocked.Decrement(ref _pending);
                }
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            // Stopped: the hooks still in the queue are dropped.
        }
    }

    private sealed record QueuedHook(
        AgentHookDefinition Hook,
        string Scope,
        AgentExecutionContext Context,
        AgentRunEvent Event,
        IHookRunEventSink? Sink);

    /// <summary>True for the run events that report a hook's own execution.</summary>
    public static bool IsHookEvent(AgentRunEventType type)
        => type is AgentRunEventType.HookStarted or AgentRunEventType.HookCompleted or AgentRunEventType.HookFailed;

    /// <summary>
    /// Runs one hook and reports it as run events: <c>HookStarted</c> before, then <c>HookCompleted</c> or <c>HookFailed</c> (also
    /// counted in <c>lari.hook.executions</c>). A hook that fails (a refused command, a tool error, an approval requirement) is logged
    /// by name and skipped, so the other hooks on the event still run. Cancellation, including the hook time limit, still ends the
    /// whole pass, after the hook is reported as <c>HookFailed</c> with the outcome <c>cancelled</c>. Reporting never changes the
    /// hook's result and carries no command text, no tool arguments and no raw error text.
    /// </summary>
    private async Task ExecuteHookAsync(
        AgentHookDefinition hook,
        string scope,
        AgentExecutionContext context,
        AgentRunEvent @event,
        IHookRunEventSink? sink,
        TimeSpan? limit,
        CancellationToken cancellationToken)
    {
        var actionType = hook.Action.Type.ToString();
        var triggerType = @event.Type.ToString();
        await ReportAsync(sink, AgentRunEventType.HookStarted, $"Hook '{hook.Name}' started ({actionType} '{hook.Action.Target}').",
            new { hookName = hook.Name, scope, triggerEventType = triggerType, actionType, target = hook.Action.Target });

        var started = Stopwatch.GetTimestamp();
        // The limit of this hook alone: passing it fails this hook and the pass goes on with the next one.
        using var hookCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (limit is { } hookLimit && hookLimit > TimeSpan.Zero)
        {
            hookCts.CancelAfter(hookLimit);
        }

        try
        {
            if (limit is { } own && own > TimeSpan.Zero)
            {
                await _executor.ExecuteAsync(hook.Action, context, @event, own, hookCts.Token);
            }
            else
            {
                await _executor.ExecuteAsync(hook.Action, context, @event, hookCts.Token);
            }

            await ReportEndAsync(AgentRunEventType.HookCompleted, HookOutcomeCompleted, null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && hookCts.IsCancellationRequested)
        {
            _logger.LogWarning(
                "Hook {HookName} ({ActionType}) passed its time limit of {Seconds} seconds for event {EventType} and was stopped.",
                hook.Name,
                hook.Action.Type,
                limit?.TotalSeconds,
                @event.Type);
            await ReportEndAsync(
                AgentRunEventType.HookFailed,
                HookOutcomeTimeout,
                $"The hook passed its time limit of {limit?.TotalSeconds:0.##} seconds.");
        }
        catch (OperationCanceledException)
        {
            await ReportEndAsync(
                AgentRunEventType.HookFailed,
                HookOutcomeCancelled,
                "The hook did not finish: the run was cancelled or the hook time limit passed.");
            throw;
        }
        catch (Exception ex)
        {
            // The warning carries the same short, redacted reason as the run stream: a command's error output may hold data, so the
            // exception itself (message, stack) is only written at debug level.
            var summary = SafeErrorSummary(hook.Action.Type, ex);
            _logger.LogWarning(
                "Hook {HookName} ({ActionType}) failed for event {EventType} and was skipped: {Reason}",
                hook.Name,
                hook.Action.Type,
                @event.Type,
                summary);
            _logger.LogDebug(ex, "Hook {HookName} failure detail.", hook.Name);
            await ReportEndAsync(AgentRunEventType.HookFailed, HookOutcomeFailed, summary);
        }

        Task ReportEndAsync(AgentRunEventType type, string outcome, string? error)
        {
            var durationMs = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            LariDiagnostics.RecordHookExecution(outcome, actionType);
            var message = error is null
                ? $"Hook '{hook.Name}' completed in {durationMs} ms."
                : $"Hook '{hook.Name}' {(outcome == HookOutcomeCancelled ? "did not finish" : "failed")}: {error}";
            object data = error is null
                ? new { hookName = hook.Name, scope, triggerEventType = triggerType, actionType, target = hook.Action.Target, durationMs, outcome }
                : new { hookName = hook.Name, scope, triggerEventType = triggerType, actionType, target = hook.Action.Target, durationMs, outcome, error };
            return ReportAsync(sink, type, message, data).AsTask();
        }
    }

    private async ValueTask ReportAsync(IHookRunEventSink? sink, AgentRunEventType type, string message, object data)
    {
        if (sink is null)
        {
            return;
        }

        try
        {
            // Reported even when the run was cancelled meanwhile: a started hook always gets its end event. The sink is bounded
            // and never throws; this guard only covers a sink that breaks that contract.
            await sink.PublishAsync(type, message, data, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "A hook run event ({EventType}) could not be published.", type);
        }
    }

    /// <summary>
    /// What a failed hook shows on the run's stream. A tool hook shows the tool error, redacted and clipped. A command hook shows
    /// only the first sentence of the failure (its exit code or time limit): the command's own error output may carry data.
    /// </summary>
    private static string SafeErrorSummary(HookActionType actionType, Exception exception)
    {
        var message = exception.Message;
        if (actionType != HookActionType.ExecuteTool)
        {
            var end = message.IndexOf(". ", StringComparison.Ordinal);
            if (end >= 0)
            {
                message = message[..(end + 1)];
            }
        }

        var (text, _) = SensitiveText.RedactAndCap(message.ReplaceLineEndings(" "), MaxErrorSummaryLength);
        return text.Length == 0 ? exception.GetType().Name : text;
    }

    private bool EvaluateCondition(AgentHookDefinition hook, AgentRunEvent @event)
    {
        if (string.IsNullOrWhiteSpace(hook.Condition))
        {
            return true;
        }

        var parsed = GetParsed(hook.Condition);
        if (parsed.Condition is null)
        {
            _logger.LogWarning(
                "Hook {HookName} skipped: its condition is invalid. {Error}", hook.Name, parsed.Error);
            return false;
        }

        return parsed.Condition.Evaluate(@event);
    }

    private ParsedCondition GetParsed(string condition)
    {
        if (_conditions.TryGetValue(condition, out var cached))
        {
            return cached;
        }

        var parsed = HookConditionEvaluator.TryParse(condition, out var result, out var error)
            ? new ParsedCondition(result, null)
            : new ParsedCondition(null, error);

        // Bounded: past the limit the condition is parsed again on each use instead of growing the cache.
        if (_conditions.Count < MaxCachedConditions)
        {
            _conditions.TryAdd(condition, parsed);
        }

        return parsed;
    }

    private sealed record ParsedCondition(HookCondition? Condition, string? Error);
}

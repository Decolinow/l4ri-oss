using System.Diagnostics;
using System.Text.RegularExpressions;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.BackgroundActions.Domain;
using Lari.AI.Core.BackgroundActions.Ports;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Tools.Pipeline;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.BackgroundActions;

/// <summary>
/// Runs approved background actions. It claims an action with a compare-and-set on the stored version (so two replicas never run the
/// same action), re-checks everything that may have changed since the decision, runs the tool through the same
/// <see cref="IToolCallPipeline"/> as an inline call with the original tenant, user and run, and records the outcome on the action.
/// The result is never fed back into the agent run.
/// </summary>
/// <remarks>
/// Guarantees: an action is claimed by one executor at a time and a claim is a write; a call that is not retry-safe is tried at most once,
/// so an executor that dies mid-call leaves the action <c>Failed</c> ("interrupted") instead of running it again. A retry-safe call (a
/// read-only tool, or one declared idempotent) is retried after a failure the tool itself marks retryable, after a rate-limit refusal
/// and after an interruption, up to <see cref="BackgroundActionOptions.MaxAttempts"/> with growing waits. Non-guarantees: a tool that
/// finishes its side effect and then loses its lease is reported as interrupted although the effect happened.
/// </remarks>
public sealed partial class BackgroundActionExecutor : BackgroundService
{
    private readonly IBackgroundActionStore _store;
    private readonly BackgroundActionNotifier _notifier;
    private readonly BackgroundActionOptions _options;
    private readonly IToolCallPipeline _pipeline;
    private readonly IToolRegistry _registry;
    private readonly IAgentRegistry? _agents;
    private readonly IAgentAccessPolicy? _agentAccess;
    private readonly ITenantStore? _tenants;
    private readonly IBudgetService? _budgets;
    private readonly ISecretEncryptionService? _encryption;
    private readonly TimeProvider _clock;
    private readonly ILogger<BackgroundActionExecutor>? _logger;
    private readonly string _owner = $"executor-{Environment.MachineName}-{Guid.NewGuid():N}";
    private readonly SemaphoreSlim _slots;
    private readonly IUserAccessStore? _users;
    private readonly ITenantMembershipStore? _memberships;

    /// <summary>Per-tenant concurrency gates (<see cref="BackgroundActionOptions.MaxConcurrencyPerTenant"/>), so one tenant cannot occupy every slot.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _tenantSlots = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How many claimable actions one pass looks at, so a tenant with a long queue does not hide the others behind it.</summary>
    private const int ClaimWindow = 500;
    private DateTimeOffset _lastSweep = DateTimeOffset.MinValue;

    /// <summary>
    /// Creates the executor. The pipeline runs the cleared tool calls; the agent, tenant and budget services are optional.
    /// </summary>
    public BackgroundActionExecutor(
        IBackgroundActionStore store,
        BackgroundActionNotifier notifier,
        BackgroundActionOptions options,
        IToolCallPipeline pipeline,
        IToolRegistry registry,
        IAgentRegistry? agents = null,
        IAgentAccessPolicy? agentAccess = null,
        ITenantStore? tenants = null,
        IBudgetService? budgets = null,
        ISecretEncryptionService? encryption = null,
        TimeProvider? clock = null,
        ILogger<BackgroundActionExecutor>? logger = null,
        IUserAccessStore? users = null,
        ITenantMembershipStore? memberships = null)
    {
        _users = users;
        _memberships = memberships;
        _store = store;
        _notifier = notifier;
        _options = options;
        _pipeline = pipeline;
        _registry = registry;
        _agents = agents;
        _agentAccess = agentAccess;
        _tenants = tenants;
        _budgets = budgets;
        _encryption = encryption;
        _clock = clock ?? TimeProvider.System;
        _logger = logger;
        _slots = new SemaphoreSlim(options.MaxConcurrency, options.MaxConcurrency);
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.ExecutorEnabled)
        {
            return;
        }

        var running = new List<Task>();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await SweepIfDueAsync(stoppingToken).ConfigureAwait(false);
                running.RemoveAll(task => task.IsCompleted);
                var free = _slots.CurrentCount;
                if (free > 0)
                {
                    var claimable = await _store.ListClaimableAsync(_clock.GetUtcNow(), Math.Max(free, ClaimWindow), stoppingToken).ConfigureAwait(false);
                    foreach (var action in OrderFairly(claimable))
                    {
                        if (!await _slots.WaitAsync(0, stoppingToken).ConfigureAwait(false))
                        {
                            break;
                        }

                        var tenantSlot = TenantSlot(action.TenantId);
                        if (!await tenantSlot.WaitAsync(0, stoppingToken).ConfigureAwait(false))
                        {
                            // This tenant already runs its share; leave its action queued and let another tenant use the slot.
                            _slots.Release();
                            continue;
                        }

                        running.Add(Task.Run(() => RunHeldSlotAsync(action, tenantSlot, stoppingToken), CancellationToken.None));
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                _logger?.LogError(exception, "Background action executor pass failed.");
            }

            try
            {
                await Task.Delay(_options.PollInterval, _clock, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        // Let the calls in flight record how they ended (they see the cancellation and end as interrupted).
        await Task.WhenAll(running).ConfigureAwait(false);
    }

    private SemaphoreSlim TenantSlot(string tenantId)
        => _tenantSlots.GetOrAdd(tenantId, _ => new SemaphoreSlim(_options.MaxConcurrencyPerTenant, _options.MaxConcurrencyPerTenant));

    /// <summary>
    /// Interleaves the claimable actions across tenants (each tenant's own order is kept), so the oldest action of every tenant is tried
    /// before the second of any: a tenant with a long queue cannot keep the others waiting behind it.
    /// </summary>
    internal static IReadOnlyList<BackgroundAction> OrderFairly(IReadOnlyList<BackgroundAction> claimable)
    {
        var byTenant = claimable
            .GroupBy(action => action.TenantId, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.ToArray())
            .ToArray();
        var ordered = new List<BackgroundAction>(claimable.Count);
        for (var round = 0; ordered.Count < claimable.Count; round++)
        {
            foreach (var queue in byTenant)
            {
                if (round < queue.Length)
                {
                    ordered.Add(queue[round]);
                }
            }
        }

        return ordered;
    }

    private async Task RunHeldSlotAsync(BackgroundAction action, SemaphoreSlim tenantSlot, CancellationToken stoppingToken)
    {
        try
        {
            await ProcessAsync(action, stoppingToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger?.LogError(exception, "Background action {ActionId} could not be processed.", action.Id);
        }
        finally
        {
            tenantSlot.Release();
            _slots.Release();
        }
    }

    /// <summary>
    /// One pass: sweeps if due, then claims and runs every action that is ready (up to the free slots), waiting for them to end. The
    /// hosted loop does the same without waiting; this entry point makes the executor deterministic for tests and tools.
    /// </summary>
    public async Task<int> ProcessAvailableAsync(CancellationToken cancellationToken = default)
    {
        await SweepAsync(cancellationToken).ConfigureAwait(false);
        var claimable = await _store.ListClaimableAsync(_clock.GetUtcNow(), Math.Max(_options.MaxConcurrency * 4, ClaimWindow), cancellationToken).ConfigureAwait(false);
        var tasks = new List<Task<bool>>();
        foreach (var action in OrderFairly(claimable).Take(_options.MaxConcurrency * 4))
        {
            await _slots.WaitAsync(cancellationToken).ConfigureAwait(false);
            var tenantSlot = TenantSlot(action.TenantId);
            await tenantSlot.WaitAsync(cancellationToken).ConfigureAwait(false);
            tasks.Add(Task.Run(async () =>
            {
                try
                {
                    return await ProcessAsync(action, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    tenantSlot.Release();
                    _slots.Release();
                }
            }, CancellationToken.None));
        }

        var outcomes = await Task.WhenAll(tasks).ConfigureAwait(false);
        return outcomes.Count(claimed => claimed);
    }

    private async Task SweepIfDueAsync(CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        if (now - _lastSweep < _options.SweepInterval)
        {
            return;
        }

        _lastSweep = now;
        await SweepAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Expires pending actions past their expiry, settles running actions whose lease ended (an executor died: retry-safe ones go back
    /// to the queue, the rest end as Failed "interrupted") and deletes finished actions past their retention.
    /// </summary>
    public async Task SweepAsync(CancellationToken cancellationToken = default)
    {
        var now = _clock.GetUtcNow();

        foreach (var pending in await _store.ListExpiredPendingAsync(now, 100, cancellationToken).ConfigureAwait(false))
        {
            var expired = await _store.TryUpdateAsync(pending.Expire(now, _options.ResultRetention), pending.Version, cancellationToken).ConfigureAwait(false);
            if (expired is not null)
            {
                await _notifier.ExpiredAsync(expired, cancellationToken).ConfigureAwait(false);
            }
        }

        foreach (var stale in await _store.ListStaleRunningAsync(now, 100, cancellationToken).ConfigureAwait(false))
        {
            await SettleInterruptedAsync(stale, "The executor stopped before the action finished.", cancellationToken).ConfigureAwait(false);
        }

        await _store.DeleteRetentionExpiredAsync(now, 500, cancellationToken).ConfigureAwait(false);

        // The pending-age gauge reads what this pass saw; a failed read keeps the last value and never fails the sweep.
        try
        {
            LariDiagnostics.SetOldestPendingAction(await _store.GetOldestPendingAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger?.LogDebug(exception, "Could not read the oldest pending background action for the age gauge.");
        }
    }

    /// <summary>Claims and runs one action. <c>false</c> when another executor (or a cancellation) got there first.</summary>
    public async Task<bool> ProcessAsync(BackgroundAction candidate, CancellationToken stoppingToken)
    {
        var now = _clock.GetUtcNow();
        if (candidate.Status != BackgroundActionStatus.Approved)
        {
            return false;
        }

        var claimed = await _store.TryUpdateAsync(
            candidate.Claim(_owner, _options.LeaseDuration, now), candidate.Version, CancellationToken.None).ConfigureAwait(false);
        if (claimed is null)
        {
            return false;
        }

        await _notifier.StartedAsync(claimed, CancellationToken.None).ConfigureAwait(false);
        await using var lease = new LeaseKeeper(this, claimed);
        try
        {
            await RunClaimedAsync(lease, stoppingToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!lease.ToolMayHaveStarted && lease.Current.Attempts < _options.MaxAttempts)
        {
            // An infrastructure dependency failed before the tool body began (the revalidation lookups, the authorization store, the step
            // store): nothing ran, so trying again cannot repeat a side effect, whatever the tool's retry safety. Once the tool may have
            // started (ToolMayHaveStarted) the action is never requeued here: at-most-once for side effects holds.
            _logger?.LogWarning(exception, "Background action {ActionId} hit an infrastructure error before the tool started; trying again later.", claimed.Id);
            var stopping = exception is OperationCanceledException && stoppingToken.IsCancellationRequested;
            await RequeueAsync(
                lease,
                stopping ? "The executor was stopped before the call started." : $"A dependency failed before the tool started: {SensitiveText.RedactSecrets(exception.Message)}",
                stopping ? "interrupted" : "executor_error",
                stopping ? _clock.GetUtcNow() : null).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // Nothing below should throw, but an action must never be left Running by a bug: end it as a failure.
            _logger?.LogError(exception, "Background action {ActionId} failed unexpectedly.", claimed.Id);
            await FinishFailedAsync(lease, $"The executor failed: {exception.Message}", "executor_error").ConfigureAwait(false);
        }

        return true;
    }

    private async Task RunClaimedAsync(LeaseKeeper lease, CancellationToken stoppingToken)
    {
        var action = lease.Current;

        var blocked = await RevalidateAsync(action, stoppingToken).ConfigureAwait(false);
        if (blocked is not null)
        {
            await FinishFailedAsync(lease, blocked.Value.Message, blocked.Value.Code).ConfigureAwait(false);
            return;
        }

        var arguments = BackgroundActionService.Unprotect(action, _encryption);
        if (arguments is null)
        {
            await FinishFailedAsync(lease, "The arguments of the action could not be read.", "arguments_unreadable").ConfigureAwait(false);
            return;
        }

        // A retry gets its own tool call id: the step store keys on run and tool call id, and the first attempt's record (completed
        // with an error, or begun and never completed) must not answer the retry.
        var toolUseId = action.Attempts <= 1 ? action.ToolCallId : $"{action.ToolCallId}~{action.Attempts}";
        var invocation = new ToolInvocationContext(toolUseId, action.ToolName, arguments, new AgentRunId(action.RunId), action.TenantId)
        {
            UserId = action.UserId,
            SessionId = action.SessionId ?? string.Empty,
            PermissionCeiling = action.PermissionCeiling,
            ApprovalGranted = action.RequiresApproval,
            ApprovedBy = action.RequiresApproval ? action.DecidedBy : null
        };
        var request = new ToolCallRequest(invocation, ToolCallOrigin.BackgroundExecutor)
        {
            Approval = new ToolCallApproval(true, action.DecisionReason, action.DecidedBy),
            MaxInlineCharacters = _options.MaxResultCharacters,
            ExecutionTimeout = _options.ExecutionTimeout
        };

        PreparedToolCall prepared;
        try
        {
            prepared = await _pipeline.PrepareAsync(request, lease.Token(stoppingToken)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await SettleInterruptedAsync(lease, "The executor was stopped before the call started.").ConfigureAwait(false);
            return;
        }

        if (prepared.Status != ToolCallStatus.Ready)
        {
            await FinishFailedAsync(
                lease,
                prepared.Message ?? $"The tool call was refused ({prepared.Status}).",
                prepared.Status switch
                {
                    ToolCallStatus.Denied => ToolErrorCodes.Denied,
                    ToolCallStatus.NotVisible => "tool_unavailable",
                    ToolCallStatus.InvalidArguments => prepared.ErrorCode ?? ToolErrorCodes.InvalidArguments,
                    _ => prepared.Status.ToString()
                }).ConfigureAwait(false);
            return;
        }

        if (prepared.Descriptor is { } live && live.Risk > action.Risk)
        {
            await FinishFailedAsync(
                lease,
                $"The risk of tool '{action.ToolName}' rose from {action.Risk} to {live.Risk} after the action was approved; it was not run.",
                "risk_changed").ConfigureAwait(false);
            return;
        }

        ToolCallResult outcome;
        try
        {
            // From here the tool body may run: an exception is a failure of the call, never a reason to run it again, unless the
            // pipeline says it did not start (the step store failed before the tool).
            lease.ToolMayHaveStarted = true;
            // The tool may tell how far it is (BackgroundActionProgress.ReportAsync): the report is stored on the action and published.
            using var progressScope = BackgroundActionProgress.Begin((percent, message) => lease.ReportProgressAsync(percent, message));
            outcome = await _pipeline.InvokeAsync(prepared, lease.Token(stoppingToken)).ConfigureAwait(false);
        }
        catch (ToolCallNotStartedException)
        {
            lease.ToolMayHaveStarted = false;
            throw;
        }
        catch (OperationCanceledException)
        {
            await SettleInterruptedAsync(lease, "The executor was stopped while the tool was running.", prepared.Descriptor).ConfigureAwait(false);
            return;
        }

        if (lease.Lost)
        {
            // Another executor took over the lease: it owns the outcome now and this one must not write over it.
            _logger?.LogWarning("Background action {ActionId} lost its lease while running; the outcome was not recorded by this executor.", action.Id);
            return;
        }

        await RecordOutcomeAsync(lease, outcome, stoppingToken).ConfigureAwait(false);
    }

    private async Task RecordOutcomeAsync(LeaseKeeper lease, ToolCallResult outcome, CancellationToken stoppingToken)
    {
        var action = lease.Current;
        var result = outcome.Result;
        switch (outcome.Status)
        {
            case ToolCallStatus.Completed when !result.IsError:
            {
                var (text, truncated) = SensitiveText.RedactAndCap(result.Response, _options.MaxResultCharacters);
                var reference = ExtractReference(result.Response);
                await FinishAsync(
                    lease,
                    current => current.Succeed(text, truncated || reference is not null, reference, _clock.GetUtcNow(), _options.ResultRetention),
                    _notifier.SucceededAsync).ConfigureAwait(false);
                return;
            }

            case ToolCallStatus.Limited:
                // The pipeline refused the call (a rate limit): nothing ran, so it is safe to try again whatever the tool's side effects.
                if (action.Attempts < _options.MaxAttempts)
                {
                    await RequeueAsync(lease, "The tool is rate limited for this tenant; trying again later.", ToolErrorCodes.Limited).ConfigureAwait(false);
                }
                else
                {
                    await FinishFailedAsync(lease, "The tool stayed rate limited until the attempts ran out; it was not run.", ToolErrorCodes.Limited).ConfigureAwait(false);
                }

                return;

            case ToolCallStatus.Completed:
            {
                // The tool itself reported an error. It is retried only when it says the same call may work later AND the call is safe to repeat.
                var descriptor = outcome.Descriptor;
                var message = SensitiveText.RedactAndCap(result.Response, _options.MaxResultCharacters).Text;
                if (result.IsRetryable && descriptor is { IsRetrySafe: true } && action.Attempts < _options.MaxAttempts)
                {
                    await RequeueAsync(lease, message, result.ErrorCode ?? ToolErrorCodes.ToolError).ConfigureAwait(false);
                }
                else
                {
                    await FinishFailedAsync(lease, message, result.ErrorCode ?? ToolErrorCodes.ToolError).ConfigureAwait(false);
                }

                return;
            }

            default:
            {
                // A thrown exception or a timeout. A timeout may have had side effects, so the pipeline's own "retryable" flag does not count.
                var cancelled = stoppingToken.IsCancellationRequested;
                var message = SensitiveText.RedactAndCap(result.Response, _options.MaxResultCharacters).Text;
                if (cancelled)
                {
                    await SettleInterruptedAsync(lease, "The executor was stopped while the tool was running.", outcome.Descriptor).ConfigureAwait(false);
                }
                else
                {
                    await FinishFailedAsync(lease, message, result.ErrorCode ?? ToolErrorCodes.ToolFailed).ConfigureAwait(false);
                }

                return;
            }
        }
    }

    /// <summary>The checks that can fail between the decision and the run. A returned value means the action must not run.</summary>
    /// <summary>True when no user store is registered (an embedded host without accounts) or the user exists, is active and has an active membership in the tenant.</summary>
    private async Task<bool> UserIsStillActiveAsync(BackgroundAction action, CancellationToken cancellationToken)
    {
        if (_users is null)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(action.UserId))
        {
            return false;
        }

        var account = await _users.GetByIdAsync(action.TenantId, action.UserId, cancellationToken).ConfigureAwait(false);
        if (account?.Profile.IsActive != true)
        {
            return false;
        }

        if (_memberships is not null)
        {
            var membership = await _memberships.GetAsync(action.UserId, action.TenantId, cancellationToken).ConfigureAwait(false);
            if (membership is not { IsActive: true })
            {
                return false;
            }
        }

        return true;
    }

    private async Task<(string Message, string Code)?> RevalidateAsync(BackgroundAction action, CancellationToken cancellationToken)
    {
        if (_tenants is not null)
        {
            var tenant = await _tenants.GetAsync(action.TenantId, cancellationToken).ConfigureAwait(false);
            // A tenant with no catalog record (a host that never fills the catalog) is not an inactive one; only a suspended or deleted tenant stops its actions.
            if (tenant is not null && tenant.Status != TenantStatus.Active)
            {
                return ("The tenant is not active; the action was not run.", "tenant_inactive");
            }
        }

        // The requesting user must still exist, be active and belong to the tenant, whatever the tool or the agent require: a user
        // deactivated or removed after the request (or the approval) must not have their action run in their name.
        if (!await UserIsStillActiveAsync(action, cancellationToken).ConfigureAwait(false))
        {
            return ("The user who requested the action no longer exists, is inactive or no longer belongs to the tenant; the action was not run.", "user_inactive");
        }

        AgentDefinition? agent = null;
        if (_agents is not null)
        {
            agent = await _agents.GetAsync(new AgentId(action.AgentId), action.TenantId, null, cancellationToken).ConfigureAwait(false);
            if (agent is null || !agent.IsEnabled)
            {
                return ("The agent that requested the action no longer exists or is disabled; the action was not run.", "agent_unavailable");
            }
        }

        if (agent is not null && _agentAccess is not null
            && !await _agentAccess.CanRunAsync(agent, action.TenantId, action.UserId, cancellationToken).ConfigureAwait(false))
        {
            return ("The user who requested the action may no longer use this agent; the action was not run.", ToolErrorCodes.Denied);
        }

        var descriptor = await _registry.GetDescriptorAsync(action.ToolName, action.TenantId, cancellationToken).ConfigureAwait(false);
        if (descriptor is null)
        {
            return ($"Tool '{action.ToolName}' is no longer registered or enabled for this tenant; the action was not run.", "tool_unavailable");
        }

        if (descriptor.EffectiveRequiresApproval && !action.RequiresApproval)
        {
            return ($"Tool '{action.ToolName}' now requires approval but this action was queued without it; it was not run.", "approval_now_required");
        }

        if (_budgets is not null)
        {
            var status = await _budgets.GetStatusAsync(action.TenantId, action.UserId, action.AgentId.ToString(), cancellationToken).ConfigureAwait(false);
            if (status.IsExceeded)
            {
                return ($"The budget ({status.Budget.LimitType}) is exceeded; the action was not run.", "budget_exceeded");
            }
        }

        return null;
    }

    private async Task SettleInterruptedAsync(BackgroundAction stale, string why, CancellationToken cancellationToken)
    {
        var descriptor = await _registry.GetDescriptorAsync(stale.ToolName, stale.TenantId, cancellationToken).ConfigureAwait(false);
        var now = _clock.GetUtcNow();
        BackgroundAction next;
        var retry = descriptor is { IsRetrySafe: true } && stale.Attempts < _options.MaxAttempts;
        if (stale.CancelRequestedAt is not null)
        {
            next = Cancelled(stale);
        }
        else if (retry)
        {
            next = stale.Requeue("Interrupted: " + why, "interrupted", now + _options.BackoffFor(stale.Attempts + 1));
        }
        else
        {
            next = stale.Fail(
                "Interrupted: " + why + (descriptor is { IsRetrySafe: true } ? " The attempts ran out." : " It was not run again because the tool is not safe to repeat."),
                "interrupted",
                now,
                _options.ResultRetention);
        }

        var stored = await _store.TryUpdateAsync(next, stale.Version, cancellationToken).ConfigureAwait(false);
        if (stored is not null && stored.Status == BackgroundActionStatus.Failed)
        {
            await _notifier.FailedAsync(stored, cancellationToken).ConfigureAwait(false);
        }
        else if (stored is not null && stored.Status == BackgroundActionStatus.Cancelled)
        {
            await _notifier.CancelledAsync(stored, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task SettleInterruptedAsync(LeaseKeeper lease, string why, ToolDescriptor? descriptor = null)
    {
        descriptor ??= await _registry.GetDescriptorAsync(lease.Current.ToolName, lease.Current.TenantId, CancellationToken.None).ConfigureAwait(false);
        var now = _clock.GetUtcNow();
        if (descriptor is { IsRetrySafe: true } && lease.Current.Attempts < _options.MaxAttempts)
        {
            await RequeueAsync(lease, "Interrupted: " + why, "interrupted", now).ConfigureAwait(false);
        }
        else
        {
            await FinishFailedAsync(
                lease,
                "Interrupted: " + why + (descriptor is { IsRetrySafe: true } ? " The attempts ran out." : " It was not run again because the tool is not safe to repeat."),
                "interrupted").ConfigureAwait(false);
        }
    }

    private Task RequeueAsync(LeaseKeeper lease, string error, string? code, DateTimeOffset? notBefore = null)
        => FinishAsync(
            lease,
            current => current.Requeue(error, code, notBefore ?? _clock.GetUtcNow() + _options.BackoffFor(current.Attempts + 1)),
            null);

    private Task FinishFailedAsync(LeaseKeeper lease, string error, string? code)
        => FinishAsync(
            lease,
            current => current.Fail(SensitiveText.RedactSecrets(error), code, _clock.GetUtcNow(), _options.ResultRetention),
            _notifier.FailedAsync);

    private async Task FinishAsync(
        LeaseKeeper lease,
        Func<BackgroundAction, BackgroundAction> transition,
        Func<BackgroundAction, CancellationToken, Task>? notify)
    {
        // The renewal stops first: it also writes the action, and the final write must be the last one.
        var current = await lease.StopAsync().ConfigureAwait(false);
        if (current is null)
        {
            return;
        }

        BackgroundAction? stored = null;
        for (var attempt = 0; attempt < 3 && stored is null; attempt++)
        {
            var next = transition(current);
            // A cancellation was asked for and the call did not succeed: it ends cancelled, and is never tried again.
            if (current.CancelRequestedAt is not null && next.Status != BackgroundActionStatus.Succeeded)
            {
                next = Cancelled(current);
                notify = _notifier.CancelledAsync;
            }

            stored = await _store.TryUpdateAsync(next, current.Version, CancellationToken.None).ConfigureAwait(false);
            if (stored is null)
            {
                // A request to cancel can land after the last read: take it in and write the outcome on top of it.
                var latest = await _store.GetAsync(current.TenantId, current.Id, CancellationToken.None).ConfigureAwait(false);
                if (latest is null || !IsCancelRequestOf(latest, current))
                {
                    break;
                }

                current = latest;
            }
        }

        if (stored is null)
        {
            _logger?.LogWarning("Background action {ActionId} changed while it was running; its outcome was not recorded by this executor.", current.Id);
            return;
        }

        if (notify is not null)
        {
            await notify(stored, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private BackgroundAction Cancelled(BackgroundAction running)
        => running.Cancel(running.CancelRequestedBy, running.CancelReason, _clock.GetUtcNow(), _options.ResultRetention) with
        {
            Error = "Cancelled while it was running; part of its effect may already have happened."
        };

    // Whether the stored action is the claim this executor holds plus a request to cancel it.
    private static bool IsCancelRequestOf(BackgroundAction latest, BackgroundAction held)
        => latest.Status == BackgroundActionStatus.Running
            && latest.FencingToken == held.FencingToken
            && latest.CancelRequestedAt is not null
            && held.CancelRequestedAt is null;

    [GeneratedRegex("saved to '([^']+)'")]
    private static partial Regex SavedTo();

    private static string? ExtractReference(string? response)
    {
        if (string.IsNullOrEmpty(response) || !response.StartsWith("Tool output exceeded", StringComparison.Ordinal))
        {
            return null;
        }

        var match = SavedTo().Match(response);
        return match.Success ? match.Groups[1].Value : null;
    }

    /// <summary>Holds the lease of one claimed action: renews it while the tool runs and says when it was lost.</summary>
    private sealed class LeaseKeeper : IAsyncDisposable
    {
        private readonly BackgroundActionExecutor _owner;
        private readonly CancellationTokenSource _stop = new();
        private readonly CancellationTokenSource _lost = new();
        private readonly CancellationTokenSource _cancelled = new();
        private readonly Task _renewal;
        private readonly object _gate = new();
        // Both the lease renewal and a progress report write the action under its version: one write at a time, or the second would
        // read the first as a lost lease.
        private readonly SemaphoreSlim _writeGate = new(1, 1);
        private BackgroundAction _current;
        private bool _stopped;
        private DateTimeOffset? _lastProgressAt;

        public LeaseKeeper(BackgroundActionExecutor owner, BackgroundAction claimed)
        {
            _owner = owner;
            _current = claimed;
            _renewal = Task.Run(RenewLoopAsync);
        }

        public BackgroundAction Current
        {
            get { lock (_gate) { return _current; } }
        }

        public bool Lost => _lost.IsCancellationRequested;

        /// <summary>True once the call has been handed to the pipeline's invocation stage, where the tool body may run.</summary>
        public volatile bool ToolMayHaveStarted;

        private CancellationTokenSource? _linked;

        /// <summary>A token that ends when the host stops, the lease is lost or the action is asked to cancel. One linked source per keeper, disposed with it.</summary>
        public CancellationToken Token(CancellationToken stoppingToken)
            => (_linked ??= CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, _lost.Token, _cancelled.Token)).Token;

        private async Task RenewLoopAsync()
        {
            var renewEvery = TimeSpan.FromTicks(Math.Max(TimeSpan.TicksPerMillisecond * 50, _owner._options.LeaseDuration.Ticks / 3));
            // Between renewals the action is read, so a request to cancel is seen within the poll interval.
            var tick = renewEvery < _owner._options.PollInterval ? renewEvery : _owner._options.PollInterval;
            var renewedAt = Stopwatch.GetTimestamp();
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    await Task.Delay(tick, _owner._clock, _stop.Token).ConfigureAwait(false);
                    await _writeGate.WaitAsync(_stop.Token).ConfigureAwait(false);
                    try
                    {
                        BackgroundAction snapshot;
                        lock (_gate)
                        {
                            if (_stopped)
                            {
                                return;
                            }

                            snapshot = _current;
                        }

                        try
                        {
                            if (Stopwatch.GetElapsedTime(renewedAt) >= renewEvery)
                            {
                                var renewed = await _owner._store.TryUpdateAsync(
                                    snapshot.RenewLease(_owner._clock.GetUtcNow() + _owner._options.LeaseDuration),
                                    snapshot.Version,
                                    CancellationToken.None).ConfigureAwait(false);
                                if (renewed is not null)
                                {
                                    Adopt(renewed);
                                    renewedAt = Stopwatch.GetTimestamp();
                                }
                                else if (!await TryAdoptCancelRequestAsync(snapshot).ConfigureAwait(false))
                                {
                                    _lost.Cancel();
                                    return;
                                }
                            }
                            else if (snapshot.CancelRequestedAt is null)
                            {
                                await TryAdoptCancelRequestAsync(snapshot).ConfigureAwait(false);
                            }
                        }
                        catch (Exception exception) when (exception is not OperationCanceledException)
                        {
                            // A store hiccup is not a lost lease: the next tick tries again. If the store stays down past the lease, the
                            // recovery sweep settles the action, and this executor's own final write is refused by the version check.
                            _owner._logger?.LogWarning(exception, "Could not renew the lease of background action {ActionId}; will retry.", snapshot.Id);
                        }
                    }
                    finally
                    {
                        _writeGate.Release();
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        private void Adopt(BackgroundAction stored)
        {
            lock (_gate)
            {
                _current = stored;
            }
        }

        // Takes in a request to cancel written by someone else, and stops the call. False when the action is not held with one.
        private async Task<bool> TryAdoptCancelRequestAsync(BackgroundAction held)
        {
            var latest = await _owner._store.GetAsync(held.TenantId, held.Id, CancellationToken.None).ConfigureAwait(false);
            if (latest is null || !IsCancelRequestOf(latest, held))
            {
                return false;
            }

            Adopt(latest);
            await _cancelled.CancelAsync().ConfigureAwait(false);
            return true;
        }

        /// <summary>
        /// Stores and publishes what the running tool reported (see <see cref="BackgroundActionProgress"/>). A report closer than
        /// <see cref="BackgroundActionOptions.ProgressMinInterval"/> to the last stored one is dropped; one that arrives once the
        /// action is settled, or whose write fails, is dropped too. It never throws.
        /// </summary>
        public async ValueTask ReportProgressAsync(int? percent, string? message)
        {
            try
            {
                await _writeGate.WaitAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }

            try
            {
                BackgroundAction snapshot;
                lock (_gate)
                {
                    if (_stopped || Lost)
                    {
                        return;
                    }

                    snapshot = _current;
                }

                var now = _owner._clock.GetUtcNow();
                if (_lastProgressAt is { } last && now - last < _owner._options.ProgressMinInterval)
                {
                    return;
                }

                var next = snapshot.ReportProgress(percent, message is null ? null : SensitiveText.RedactSecrets(message), now);
                var stored = await _owner._store.TryUpdateAsync(next, snapshot.Version, CancellationToken.None).ConfigureAwait(false);
                if (stored is null)
                {
                    // A request to cancel wins over a progress report; any other change means the lease was lost.
                    if (!await TryAdoptCancelRequestAsync(snapshot).ConfigureAwait(false))
                    {
                        _lost.Cancel();
                    }

                    return;
                }

                Adopt(stored);

                _lastProgressAt = now;
                await _owner._notifier.ProgressAsync(stored, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // Progress is a courtesy: a store hiccup must not fail the tool that reported it.
                _owner._logger?.LogWarning(exception, "Could not store the progress of background action {ActionId}.", Current.Id);
            }
            finally
            {
                _writeGate.Release();
            }
        }

        /// <summary>Stops the renewal and returns the action as last stored, or <c>null</c> when the lease was lost.</summary>
        public async Task<BackgroundAction?> StopAsync()
        {
            // A progress write in flight finishes first, so the final write is the last one.
            await _writeGate.WaitAsync().ConfigureAwait(false);
            try
            {
                lock (_gate)
                {
                    _stopped = true;
                }
            }
            finally
            {
                _writeGate.Release();
            }

            await _stop.CancelAsync().ConfigureAwait(false);
            await _renewal.ConfigureAwait(false);
            return Lost ? null : Current;
        }

        public async ValueTask DisposeAsync()
        {
            await StopAsync().ConfigureAwait(false);
            _linked?.Dispose();
            _writeGate.Dispose();
            _stop.Dispose();
            _lost.Dispose();
            _cancelled.Dispose();
        }
    }
}

using Lari.AI.Core.BackgroundActions.Ports;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Core.Webhooks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Secrets.Recryption;

/// <summary>
/// Re-encrypts, in the background, every stored value that depends on a retired encryption key, so the key can be removed from
/// <c>LARI_ENCRYPTION_PREVIOUS_KEYS</c>. It reads the tenant secrets (provider keys, integration credentials, MCP OAuth tokens), the
/// secret parameters of modules, the MFA secrets, the webhook signing secrets, the arguments of background actions that have not
/// ended and the provider data of pending generation jobs, and rewrites each value that is not <c>v3:{currentKeyId}:{nonce}</c>.
/// <para>
/// A run is resumable without a cursor: it only writes values that are not under the current key yet, so a run that stopped (a restart,
/// a failure) is continued by starting another, and several replicas may run at once (each value is written only if it still is what
/// was read). A run reports, per store, how many values it read, kept, rewrote, could not read and left because they changed
/// meanwhile; <see cref="RecryptionRunReport.CanRemovePreviousKeys"/> is true when nothing depends on a retired key any more.
/// A dry run counts without writing. The short-lived sign-in attempts of MCP OAuth (minutes) are not read: they expire by themselves.
/// </para>
/// </summary>
public sealed class SecretRecryptionService : IDisposable
{
    private readonly IServiceProvider _services;
    private readonly TimeProvider _time;
    private readonly ILogger? _logger;
    private readonly CancellationTokenSource _stopping = new();
    private readonly object _gate = new();
    private Run? _latest;

    /// <summary>Creates the service; the stores are taken from <paramref name="services"/> when a run starts.</summary>
    public SecretRecryptionService(IServiceProvider services, TimeProvider? time = null, ILogger<SecretRecryptionService>? logger = null)
    {
        _services = services;
        _time = time ?? TimeProvider.System;
        _logger = logger;
    }

    /// <summary>Whether the host's encryption service names its keys, which a re-encryption needs.</summary>
    public bool IsSupported => _services.GetService<ISecretEncryptionService>() is IKeyAwareSecretEncryption;

    /// <summary>The id of the key values are written with; <see langword="null"/> when <see cref="IsSupported"/> is false.</summary>
    public string? CurrentKeyId => (_services.GetService<ISecretEncryptionService>() as IKeyAwareSecretEncryption)?.CurrentKeyId;

    /// <summary>The progress of the run that is going on, or the result of the last one; <see langword="null"/> when none ran since the host started.</summary>
    public RecryptionRunReport? GetLatest()
    {
        lock (_gate)
        {
            return _latest?.Snapshot();
        }
    }

    /// <summary>
    /// Starts a run in the background and returns at once with its report. When a run is already going on, nothing starts and
    /// <paramref name="started"/> is false with the report of the run that is going on.
    /// </summary>
    public RecryptionRunReport Start(bool dryRun, out bool started)
    {
        lock (_gate)
        {
            if (_latest is { State: RecryptionRunState.Running } running)
            {
                started = false;
                return running.Snapshot();
            }

            var run = Prepare(dryRun);
            _latest = run;
            started = true;
            if (run.State == RecryptionRunState.Running)
            {
                _ = Task.Run(() => ExecuteAsync(run, _stopping.Token));
            }

            return run.Snapshot();
        }
    }

    /// <summary>Runs a pass and returns when it ends (the background run, awaited; for a command line and for tests).</summary>
    public async ValueTask<RecryptionRunReport> RunAsync(bool dryRun, CancellationToken cancellationToken = default)
    {
        Run run;
        lock (_gate)
        {
            if (_latest is { State: RecryptionRunState.Running })
            {
                throw new InvalidOperationException("A re-encryption run is already going on.");
            }

            run = Prepare(dryRun);
            _latest = run;
        }

        if (run.State == RecryptionRunState.Running)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping.Token);
            await ExecuteAsync(run, linked.Token).ConfigureAwait(false);
        }

        return run.Snapshot();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _stopping.Cancel();
        _stopping.Dispose();
    }

    private Run Prepare(bool dryRun)
    {
        var run = new Run(Guid.CreateVersion7(), dryRun, _time.GetUtcNow());
        if (_services.GetService<ISecretEncryptionService>() is not IKeyAwareSecretEncryption encryption)
        {
            run.Fail("The host's secret encryption service does not name its keys, so stored values cannot be told apart by key.");
            run.FinishedAt = _time.GetUtcNow();
            return run;
        }

        run.Encryption = encryption;
        run.CurrentKeyId = encryption.CurrentKeyId;
        foreach (var source in CreateSources(_services))
        {
            run.Add(source);
        }

        if (run.Entries.Count == 0)
        {
            run.Fail("No store of encrypted values is registered on this host.");
            run.FinishedAt = _time.GetUtcNow();
        }

        return run;
    }

    /// <summary>The stores of encrypted values this host has registered.</summary>
    public static IReadOnlyList<ISecretRecryptionSource> CreateSources(IServiceProvider services)
    {
        var sources = new List<ISecretRecryptionSource>();
        if (services.GetService<ISecretStore>() is { } secrets)
        {
            sources.Add(new SecretStoreRecryptionSource(secrets));
        }

        if (services.GetService<IModuleConfigStore>() is { } config && services.GetService<IModuleRegistry>() is { } registry)
        {
            sources.Add(new ModuleConfigRecryptionSource(config, registry));
        }

        if (services.GetService<IUserAccessStore>() is { } users)
        {
            sources.Add(new MfaRecryptionSource(users));
        }

        if (services.GetService<IWebhookStore>() is { } webhooks)
        {
            sources.Add(new WebhookRecryptionSource(webhooks));
        }

        if (services.GetService<IBackgroundActionStore>() is { } actions)
        {
            sources.Add(new BackgroundActionRecryptionSource(actions));
        }

        if (services.GetService<IGenerationJobLedger>() is { } ledger)
        {
            sources.Add(new GenerationJobRecryptionSource(ledger));
        }

        return sources;
    }

    private async Task ExecuteAsync(Run run, CancellationToken cancellationToken)
    {
        try
        {
            var tenants = _services.GetService<ITenantStore>() is { } store
                ? (await store.ListAsync(includeDeleted: true, cancellationToken).ConfigureAwait(false)).Select(tenant => tenant.Id).ToArray()
                : [];
            foreach (var entry in run.Entries)
            {
                var pass = new RecryptionPass(run.Encryption!, tenants, run.DryRun, entry.Tally, _time);
                try
                {
                    await entry.Source.ScanAsync(pass, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    // One store failing does not stop the others; its report carries the error and the run cannot be called clean.
                    entry.Tally.Error = exception.GetType().Name + ": " + exception.Message;
                    _logger?.LogError(exception, "Re-encryption of {Source} failed", entry.Source.Name);
                }
            }

            run.State = RecryptionRunState.Completed;
        }
        catch (OperationCanceledException)
        {
            run.State = RecryptionRunState.Cancelled;
        }
        catch (Exception exception)
        {
            run.Fail(exception.GetType().Name + ": " + exception.Message);
            _logger?.LogError(exception, "Re-encryption run {RunId} failed", run.RunId);
        }
        finally
        {
            run.FinishedAt = _time.GetUtcNow();
        }

        var report = run.Snapshot();
        _logger?.LogInformation(
            "Re-encryption run {RunId} {State} (dry run: {DryRun}): {Remaining} values still depend on a retired key",
            report.RunId, report.State, report.DryRun, report.RemainingUnderOldKeys);
    }

    private sealed class Run(Guid runId, bool dryRun, DateTimeOffset startedAt)
    {
        private string? _error;

        public Guid RunId { get; } = runId;

        public bool DryRun { get; } = dryRun;

        public DateTimeOffset StartedAt { get; } = startedAt;

        public volatile RecryptionRunState State = RecryptionRunState.Running;

        public DateTimeOffset? FinishedAt { get; set; }

        public string? CurrentKeyId { get; set; }

        public IKeyAwareSecretEncryption? Encryption { get; set; }

        public List<Entry> Entries { get; } = [];

        public void Add(ISecretRecryptionSource source) => Entries.Add(new Entry(source, new RecryptionTally()));

        public void Fail(string error)
        {
            _error = error;
            State = RecryptionRunState.Failed;
        }

        public RecryptionRunReport Snapshot()
            => new(RunId, State, DryRun, CurrentKeyId, StartedAt, FinishedAt, Entries.Select(entry => entry.Tally.Snapshot(entry.Source.Name)).ToArray(), _error);
    }

    private sealed record Entry(ISecretRecryptionSource Source, RecryptionTally Tally);
}

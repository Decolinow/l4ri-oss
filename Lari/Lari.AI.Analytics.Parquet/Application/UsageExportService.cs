using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using Lari.AI.Analytics.Parquet.Configuration;
using Lari.AI.Analytics.Parquet.Keys;
using Lari.AI.Analytics.Parquet.Manifest;
using Lari.AI.Analytics.Parquet.Schemas;
using Lari.AI.Analytics.Parquet.Writers;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Shared.Concurrency;
using Lari.AI.Storage.Application;
using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Ports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Analytics.Parquet.Application;

/// <summary>
/// The Parquet export of one tenant's usage data, by closed UTC day (never by a timestamp cursor, which cannot see a late row). A day
/// is closed once <c>UtcNow &gt;= day end + GraceMinutes</c>; it is exported in full per dataset and exported again when the number of
/// rows changed (a late row), when the rollup of the day was rolled again, when the day state was deleted (repricing, force), or when
/// the schema version differs. Re-exporting writes the same deterministic keys, deletes leftover parts and writes the manifest last
/// with the next version. A failure leaves no state for the day, ends the run for the tenant and the next run resumes. The tenant is
/// exported under the lease <c>usage-export:{tenantId}</c>.
/// </summary>
public sealed class UsageExportService : IUsageExportService
{
    /// <summary>The lease of a tenant's run: <c>usage-export:{tenantId}</c>.</summary>
    public static string LeaseKey(string tenantId) => $"usage-export:{tenantId}";

    /// <summary>How long a run holds the lease between two renewals (the lease is renewed after every day).</summary>
    public static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(30);

    private const int ReadPageSize = 5000;
    private const string ParquetContentType = "application/vnd.apache.parquet";

    private readonly IUsageExportStateStore _state;
    private readonly IStorageUsageResolver _storage;
    private readonly IEmbeddingUsageStore? _ledger;
    private readonly IGenerationUsageStore? _generation;
    private readonly IUsageRollupStore? _rollups;
    private readonly IModuleEnablementStore? _modules;
    private readonly IDistributedLockService? _locks;
    private readonly UsageExportOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<UsageExportService>? _logger;
    private readonly ConcurrentDictionary<string, byte> _running = new(StringComparer.Ordinal);
    private readonly ParquetDatasetWriter _writer;
    private readonly Lazy<UsageUserKey> _userKey;
    private readonly Lazy<ParquetDatasetSchema<EmbeddingUsageRecord>> _ledgerSchema;
    private readonly Lazy<ParquetDatasetSchema<GenerationUsageRecord>> _generationSchema;
    private readonly Lazy<ParquetDatasetSchema<RollupExportRow>> _rollupSchema;

    /// <summary>Creates the service. The user-key secret is only required when the first export runs, so a host with the export disabled can still report its status.</summary>
    /// <param name="state">Store of the per-day export state and of the tenant status.</param>
    /// <param name="storage">Resolves the object storage that receives the files (the usage-export storage usage of the tenant).</param>
    /// <param name="options">The export settings (<c>Billing:Export</c>).</param>
    /// <param name="ledger">Source of the embedding ledger rows; when <see langword="null"/> that dataset has no source.</param>
    /// <param name="generation">Source of the generation rows; when <see langword="null"/> that dataset has no source.</param>
    /// <param name="rollups">Source of the daily rollups; when <see langword="null"/> that dataset has no source.</param>
    /// <param name="modules">Module enablement store used to check that the <c>usage-export-parquet</c> module is enabled for the tenant; when <see langword="null"/> the module counts as enabled.</param>
    /// <param name="locks">Distributed lock service for the per-tenant lease; when <see langword="null"/> only a runs-once-per-process guard applies.</param>
    /// <param name="time">Clock; <see langword="null"/> uses <see cref="TimeProvider.System"/>.</param>
    /// <param name="logger">Logger for failed days; may be <see langword="null"/>.</param>
    public UsageExportService(
        IUsageExportStateStore state,
        IStorageUsageResolver storage,
        UsageExportOptions options,
        IEmbeddingUsageStore? ledger = null,
        IGenerationUsageStore? generation = null,
        IUsageRollupStore? rollups = null,
        IModuleEnablementStore? modules = null,
        IDistributedLockService? locks = null,
        TimeProvider? time = null,
        ILogger<UsageExportService>? logger = null)
    {
        _state = state;
        _storage = storage;
        _options = options;
        _ledger = ledger;
        _generation = generation;
        _rollups = rollups;
        _modules = modules;
        _locks = locks;
        _time = time ?? TimeProvider.System;
        _logger = logger;
        _writer = new ParquetDatasetWriter(options.Compression);
        // The secret is only required once the export is enabled; a disabled host still reports its status.
        _userKey = new Lazy<UsageUserKey>(() => new UsageUserKey(options.UserKeySecret ?? throw new InvalidOperationException("Billing:Export:UserKeySecret is not set.")));
        _ledgerSchema = new Lazy<ParquetDatasetSchema<EmbeddingUsageRecord>>(() => LedgerRowWriter.Create(_userKey.Value));
        _generationSchema = new Lazy<ParquetDatasetSchema<GenerationUsageRecord>>(() => GenerationRowWriter.Create(_userKey.Value));
        _rollupSchema = new Lazy<ParquetDatasetSchema<RollupExportRow>>(() => RollupRowWriter.Create(_userKey.Value));
    }

    /// <inheritdoc/>
    public ValueTask<UsageExportStatus> GetStatusAsync(string tenantId, CancellationToken cancellationToken = default)
        => _state.GetStatusAsync(tenantId, cancellationToken);

    /// <inheritdoc/>
    /// <remarks>
    /// The module counts as enabled when no enablement store is registered. The next run is set only when the host switch and the module are both on: it is today's
    /// <see cref="UsageExportOptions.Schedule"/> slot (UTC) while that is still ahead or the tenant has no success since it, and tomorrow's slot otherwise.
    /// </remarks>
    public async ValueTask<UsageExportOverview> GetOverviewAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        var status = await _state.GetStatusAsync(tenantId, cancellationToken);
        var moduleEnabled = _modules is null || (await _modules.GetAsync(tenantId, UsageExportServiceExtensions.ModuleName, cancellationToken)).IsEnabled;
        DateTimeOffset? next = null;
        if (_options.Enabled && moduleEnabled)
        {
            var now = _time.GetUtcNow();
            var today = new DateTimeOffset(DateOnly.FromDateTime(now.UtcDateTime).ToDateTime(_options.Schedule), TimeSpan.Zero);
            // Today's slot while it is ahead or still not done; otherwise tomorrow's.
            next = now < today || status.LastSuccessAt is not { } success || success < today ? today : today.AddDays(1);
        }

        return new UsageExportOverview(status, _options.Enabled, moduleEnabled, _options.Datasets, next);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Returns an empty result (no days, files or rows) without doing anything when the host export is disabled or the tenant has not enabled the module. Only closed days up to the
    /// last one are exported, from <see cref="UsageExportRequest.Since"/> (default: the oldest day with data) to <see cref="UsageExportRequest.Until"/>, oldest first; the lease is renewed
    /// between days, and a failing day or a lost lease stops the run with an entry in the errors. Runs of one tenant never overlap: a second run in this process, or one that cannot get
    /// the distributed lease, throws <see cref="UsageExportInProgressException"/>.
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="tenantId"/> is null, empty or white space.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is <see langword="null"/>.</exception>
    public async ValueTask<UsageExportResult> RunAsync(string tenantId, UsageExportRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentNullException.ThrowIfNull(request);

        if (!_options.Enabled)
        {
            return new UsageExportResult(0, 0, 0, []);
        }

        if (_modules is not null && !(await _modules.GetAsync(tenantId, UsageExportServiceExtensions.ModuleName, cancellationToken)).IsEnabled)
        {
            return new UsageExportResult(0, 0, 0, []);
        }

        if (!_running.TryAdd(tenantId, 0))
        {
            throw new UsageExportInProgressException(tenantId);
        }

        IDistributedLockHandle? handle = null;
        try
        {
            if (_locks is not null)
            {
                handle = await _locks.AcquireLockAsync(LeaseKey(tenantId), LeaseDuration, cancellationToken)
                    ?? throw new UsageExportInProgressException(tenantId);
            }

            return await RunLockedAsync(tenantId, request, handle, cancellationToken);
        }
        finally
        {
            if (handle is not null)
            {
                await handle.DisposeAsync();
            }

            _running.TryRemove(tenantId, out _);
        }
    }

    private sealed record DaySource(DateOnly Day, UsageExportDataset Dataset, long Count, UsageExportDayState? State, UsageRollupDayState? RollupState);

    private async ValueTask<UsageExportResult> RunLockedAsync(
        string tenantId, UsageExportRequest request, IDistributedLockHandle? handle, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        var errors = new List<string>();
        int days = 0, files = 0;
        long rows = 0;

        try
        {
            var datasets = SelectDatasets(request);
            var lastClosed = UsageRollupFold.DayOf(now - TimeSpan.FromMinutes(_options.GraceMinutes)).AddDays(-1);
            var to = request.Until is { } until && until < lastClosed ? until : lastClosed;
            var from = request.Since ?? await OldestDayAsync(tenantId, datasets, to, cancellationToken);
            if (datasets.Count > 0 && from is { } first && first <= to)
            {
                var storage = await _storage.ResolveAsync(StorageUsages.UsageExport, tenantId, cancellationToken);
                var work = await PlanAsync(tenantId, datasets, first, to, request.Force, cancellationToken);
                var dayStates = (await _state.ListDaysAsync(tenantId, first, to, cancellationToken)).ToLookup(state => state.Day);
                foreach (var day in work.Keys.Order())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (handle is not null && days > 0 && !await handle.RenewAsync(cancellationToken))
                    {
                        errors.Add("The export lease was lost; the next run resumes.");
                        break;
                    }

                    try
                    {
                        var (writtenFiles, writtenRows) = await ExportDayAsync(
                            storage, tenantId, day, work[day], dayStates[day].ToArray(), request.Force, now, cancellationToken);
                        days++;
                        files += writtenFiles;
                        rows += writtenRows;
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        errors.Add($"{day:yyyy-MM-dd}: {exception.Message}");
                        _logger?.LogError(exception, "The usage export of day {Day} failed for a tenant; the next run resumes.", day);
                        break;
                    }
                }
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            errors.Add(exception.Message);
            _logger?.LogError(exception, "The usage export failed for a tenant before any day was written; the next run tries again.");
        }

        var previous = await _state.GetStatusAsync(tenantId, cancellationToken);
        await _state.SaveStatusAsync(
            new UsageExportStatus(
                tenantId,
                now,
                errors.Count == 0 ? now : previous.LastSuccessAt,
                errors.Count == 0 ? null : errors[0],
                previous.FilesWritten + files,
                previous.RowsWritten + rows),
            cancellationToken);
        return new UsageExportResult(days, files, rows, errors);
    }

    private IReadOnlyList<UsageExportDataset> SelectDatasets(UsageExportRequest request)
    {
        var wanted = (request.Datasets is { Count: > 0 } requested ? requested : _options.Datasets)
            .Where(dataset => _options.Datasets.Contains(dataset))
            .Distinct();
        return wanted.Where(dataset => dataset switch
        {
            UsageExportDataset.Ledger => _ledger is not null,
            UsageExportDataset.Generation => _generation is not null,
            UsageExportDataset.Rollup => _rollups is not null,
            _ => false
        }).Order().ToArray();
    }

    /// <summary>The oldest UTC day that has rows in a selected dataset, or null when there is none.</summary>
    private async ValueTask<DateOnly?> OldestDayAsync(string tenantId, IReadOnlyList<UsageExportDataset> datasets, DateOnly to, CancellationToken cancellationToken)
    {
        DateOnly? oldest = null;
        if (datasets.Contains(UsageExportDataset.Ledger) && _ledger is not null
            && await _ledger.GetBoundsAsync(tenantId, cancellationToken) is { } bounds)
        {
            oldest = UsageRollupFold.DayOf(bounds.Oldest);
        }

        if (datasets.Contains(UsageExportDataset.Generation) && _generation is not null)
        {
            var first = await _generation.ListPageAsync(tenantId, null, null, null, 1, cancellationToken);
            if (first.Count > 0)
            {
                var day = UsageRollupFold.DayOf(first[0].Timestamp);
                oldest = oldest is { } current && current < day ? current : day;
            }
        }

        if (datasets.Contains(UsageExportDataset.Rollup) && _rollups is not null)
        {
            var states = await _rollups.ListDayStatesAsync(tenantId, new DateOnly(2000, 1, 1), to, cancellationToken);
            if (states.Count > 0)
            {
                var day = states.Min(state => state.Day);
                oldest = oldest is { } current && current < day ? current : day;
            }
        }

        return oldest;
    }

    /// <summary>The datasets of each day in <paramref name="from"/> to <paramref name="to"/> that need to be exported.</summary>
    private async ValueTask<Dictionary<DateOnly, List<DaySource>>> PlanAsync(
        string tenantId, IReadOnlyList<UsageExportDataset> datasets, DateOnly from, DateOnly to, bool force, CancellationToken cancellationToken)
    {
        var plan = new Dictionary<DateOnly, List<DaySource>>();
        var states = (await _state.ListDaysAsync(tenantId, from, to, cancellationToken))
            .ToDictionary(state => (state.Day, state.Dataset));
        var since = StartOf(from);
        var untilExclusive = StartOf(to.AddDays(1));
        // Days before this have no raw rows any more (retention): a raw row found there is a late one, and the raw read of the day holds only
        // that row, so writing the day again would replace the full file with it.
        var purgedBefore = _rollups is null ? null : (await _rollups.GetTenantStateAsync(tenantId, cancellationToken)).RawPurgedBefore;

        void Consider(DaySource source)
        {
            var current = source.State;
            if (current is not null && source.Dataset != UsageExportDataset.Rollup && purgedBefore is { } purged && source.Day < purged
                && (force || current.Rows != source.Count))
            {
                _logger?.LogWarning(
                    "The {Dataset} export of day {Day} was kept as it is: the raw rows of the day were deleted by the retention, so the {Rows} rows now found there ({Exported} exported before) are late rows that are not exported.",
                    UsageParquetSchema.DatasetName(source.Dataset), source.Day, source.Count, current.Rows);
                return;
            }

            var needs = force
                || current is null
                || current.SchemaVersion != UsageExportSchema.Current
                || (source.Dataset == UsageExportDataset.Rollup
                    ? !SameInstant(current.SourceRolledAt, source.RollupState?.RolledAt)
                    : current.Rows != source.Count);
            if (needs)
            {
                if (!plan.TryGetValue(source.Day, out var list))
                {
                    plan[source.Day] = list = [];
                }

                list.Add(source);
            }
        }

        UsageExportDayState? StateOf(DateOnly day, UsageExportDataset dataset) => states.GetValueOrDefault((day, dataset));

        if (datasets.Contains(UsageExportDataset.Ledger) && _ledger is not null)
        {
            foreach (var count in await _ledger.CountByDayAsync(tenantId, since, untilExclusive, cancellationToken))
            {
                if (count.Rows > 0) Consider(new DaySource(count.Day, UsageExportDataset.Ledger, count.Rows, StateOf(count.Day, UsageExportDataset.Ledger), null));
            }
        }

        if (datasets.Contains(UsageExportDataset.Generation) && _generation is not null)
        {
            foreach (var count in await _generation.CountByDayAsync(tenantId, since, untilExclusive, cancellationToken))
            {
                if (count.Rows > 0) Consider(new DaySource(count.Day, UsageExportDataset.Generation, count.Rows, StateOf(count.Day, UsageExportDataset.Generation), null));
            }
        }

        if (datasets.Contains(UsageExportDataset.Rollup) && _rollups is not null)
        {
            foreach (var rolled in await _rollups.ListDayStatesAsync(tenantId, from, to, cancellationToken))
            {
                // A day that is not rolled, or is dirty or in another shape, is exported on a later run, after the job rolled it.
                if (rolled.IsClean) Consider(new DaySource(rolled.Day, UsageExportDataset.Rollup, 0, StateOf(rolled.Day, UsageExportDataset.Rollup), rolled));
            }
        }

        return plan;
    }

    private async ValueTask<(int Files, long Rows)> ExportDayAsync(
        IObjectStorage storage,
        string tenantId,
        DateOnly day,
        List<DaySource> sources,
        IReadOnlyList<UsageExportDayState> existingStates,
        bool force,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var previous = await ReadManifestAsync(storage, day, cancellationToken);
        var reason = ReasonFor(sources, existingStates, previous is not null, force);
        var version = Math.Max(previous?.Version ?? 0, existingStates.Select(state => state.ManifestVersion).DefaultIfEmpty(0).Max()) + 1;

        var datasets = previous?.Datasets is { } kept
            ? new Dictionary<string, UsageExportManifestDataset>(kept, StringComparer.Ordinal)
            : new Dictionary<string, UsageExportManifestDataset>(StringComparer.Ordinal);
        var saved = new List<UsageExportDayState>();
        int files = 0;
        long rows = 0;

        var rewritten = new List<(UsageExportDataset Dataset, IReadOnlyList<UsageExportManifestPart> Parts)>();
        foreach (var source in sources.OrderBy(source => source.Dataset))
        {
            // The new parts have keys of this manifest version, so they never overwrite a file the manifest in force lists: a reader that holds the old
            // manifest keeps reading the old parts until the new manifest replaces it.
            var (parts, written) = source.Dataset switch
            {
                UsageExportDataset.Ledger => await WritePartsAsync(storage, tenantId, day, version, _ledgerSchema.Value, LedgerRows(tenantId, day, cancellationToken), now, cancellationToken),
                UsageExportDataset.Generation => await WritePartsAsync(storage, tenantId, day, version, _generationSchema.Value, GenerationRows(tenantId, day, cancellationToken), now, cancellationToken),
                _ => await WritePartsAsync(storage, tenantId, day, version, _rollupSchema.Value, RollupRows(tenantId, day, source.RollupState!, cancellationToken), now, cancellationToken)
            };

            rewritten.Add((source.Dataset, parts));
            var name = UsageParquetSchema.DatasetName(source.Dataset);
            if (parts.Count > 0)
            {
                datasets[name] = new UsageExportManifestDataset { Rows = written, Parts = parts };
            }
            else
            {
                datasets.Remove(name);
            }

            files += parts.Count;
            rows += written;
            saved.Add(new UsageExportDayState(
                tenantId, day, source.Dataset, written, parts.Count, version, now, source.RollupState?.RolledAt, UsageExportSchema.Current));
        }

        if (datasets.Count > 0 || previous is not null)
        {
            var manifest = new UsageExportManifest
            {
                Schema = UsageExportSchema.Current,
                TenantId = tenantId,
                Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                Version = version,
                ExportedAt = now.UtcDateTime,
                Reason = reason,
                UserKeyAlgorithm = UsageParquetSchema.UserKeyAlgorithm,
                Datasets = datasets.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToDictionary(pair => pair.Key, pair => pair.Value),
            };
            var bytes = UsageExportManifestJson.Serialize(manifest);
            using var content = new MemoryStream(bytes);
            await storage.PutAsync(content, UsageExportKeys.Manifest(_options.Prefix, day), "application/json", bytes.Length, null, cancellationToken);
        }

        // The old parts are deleted only now that the new manifest is stored. A failure here leaves unreferenced files that the next run of the day deletes.
        foreach (var (dataset, parts) in rewritten)
        {
            await DeleteLeftoverPartsAsync(storage, day, dataset, parts, cancellationToken);
        }

        // The state is saved last and carries the rows actually written, so a row that arrived while the day was read makes the next run export it again.
        foreach (var state in saved)
        {
            await _state.SaveDayAsync(state, cancellationToken);
        }

        return (files, rows);
    }

    private static string ReasonFor(IReadOnlyList<DaySource> sources, IReadOnlyList<UsageExportDayState> existingStates, bool manifestExists, bool force)
    {
        if (force) return "forced";
        if (existingStates.Count == 0) return manifestExists ? "repriced" : "initial";
        if (sources.Any(source => source.State is { } state && state.SchemaVersion != UsageExportSchema.Current)) return "schema";
        if (sources.Any(source => source.State is not null && source.Dataset != UsageExportDataset.Rollup)) return "late-rows";
        // A rollup source without a state while the day already has a manifest: the day was repriced (its states deleted) and the job rolled it again afterwards.
        if (sources.Any(source => source.Dataset == UsageExportDataset.Rollup && (source.State is not null || manifestExists))) return "rolled";
        return "initial";
    }

    private async ValueTask<UsageExportManifest?> ReadManifestAsync(IObjectStorage storage, DateOnly day, CancellationToken cancellationToken)
    {
        var stored = await storage.GetAsync(UsageExportKeys.Manifest(_options.Prefix, day), cancellationToken);
        return stored is null ? null : UsageExportManifestJson.TryParse(stored.Content);
    }

    private async ValueTask<(List<UsageExportManifestPart> Parts, long Rows)> WritePartsAsync<TRow>(
        IObjectStorage storage,
        string tenantId,
        DateOnly day,
        int manifestVersion,
        ParquetDatasetSchema<TRow> schema,
        IAsyncEnumerable<TRow> source,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var parts = new List<UsageExportManifestPart>();
        long total = 0;
        await using var cursor = new RowCursor<TRow>(source, cancellationToken);
        var tempFolder = _options.ResolveTempPath();
        Directory.CreateDirectory(tempFolder);
        var dayText = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        while (await cursor.HasNextAsync())
        {
            var key = UsageExportKeys.Part(_options.Prefix, schema.Dataset, day, manifestVersion, parts.Count + 1);
            var metadata = new Dictionary<string, string>
            {
                [UsageParquetSchema.MetadataSchemaVersion] = UsageParquetSchema.Version.ToString(CultureInfo.InvariantCulture),
                [UsageParquetSchema.MetadataDataset] = UsageParquetSchema.DatasetName(schema.Dataset),
                [UsageParquetSchema.MetadataTenantId] = tenantId,
                [UsageParquetSchema.MetadataDay] = dayText,
                [UsageParquetSchema.MetadataExportedAt] = now.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                [UsageParquetSchema.MetadataUserKeyAlgorithm] = UsageParquetSchema.UserKeyAlgorithm,
            };

            // Parquet needs a seekable stream and the S3 and GCS providers spool uploads under the small /tmp of the chart, so each file
            // is built in a temporary file under Billing:Export:TempPath, handed to the provider and removed again.
            var path = Path.Combine(tempFolder, $"{Guid.NewGuid():N}.parquet.tmp");
            await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
            var written = await _writer.WriteAsync(file, schema, cursor, _options.MaxRowsPerFile, metadata, cancellationToken);
            await file.FlushAsync(cancellationToken);
            file.Position = 0;
            await storage.PutAsync(file, key, ParquetContentType, file.Length, null, cancellationToken);

            parts.Add(new UsageExportManifestPart
            {
                Key = key,
                Rows = written.Rows,
                Bytes = file.Length,
                MinTimestamp = written.MinTimestamp?.UtcDateTime,
                MaxTimestamp = written.MaxTimestamp?.UtcDateTime,
            });
            total += written.Rows;
        }

        return (parts, total);
    }

    private async ValueTask DeleteLeftoverPartsAsync(
        IObjectStorage storage, DateOnly day, UsageExportDataset dataset, IReadOnlyList<UsageExportManifestPart> current, CancellationToken cancellationToken)
    {
        var keep = current.Select(part => part.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var key in await storage.ListAsync(UsageExportKeys.DayFolder(_options.Prefix, dataset, day), cancellationToken))
        {
            if (UsageExportKeys.IsPartKey(key) && !keep.Contains(key))
            {
                await storage.DeleteAsync(key, cancellationToken);
            }
        }
    }

    private async IAsyncEnumerable<EmbeddingUsageRecord> LedgerRows(string tenantId, DateOnly day, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        UsagePageCursor? cursor = null;
        var since = StartOf(day);
        var until = StartOf(day.AddDays(1)).AddTicks(-1); // the window bound is inclusive
        for (;;)
        {
            var page = await _ledger!.ListPageAsync(tenantId, since, until, cursor, ReadPageSize, cancellationToken);
            foreach (var row in page) yield return row;
            if (page.Count < ReadPageSize) yield break;
            cursor = new UsagePageCursor(page[^1].Timestamp, page[^1].Id);
        }
    }

    private async IAsyncEnumerable<GenerationUsageRecord> GenerationRows(string tenantId, DateOnly day, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        UsagePageCursor? cursor = null;
        var since = StartOf(day);
        var until = StartOf(day.AddDays(1)).AddTicks(-1);
        for (;;)
        {
            var page = await _generation!.ListPageAsync(tenantId, since, until, cursor, ReadPageSize, cancellationToken);
            foreach (var row in page) yield return row;
            if (page.Count < ReadPageSize) yield break;
            cursor = new UsagePageCursor(page[^1].Timestamp, page[^1].Id);
        }
    }

    private async IAsyncEnumerable<RollupExportRow> RollupRows(string tenantId, DateOnly day, UsageRollupDayState rolled, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var rows = await _rollups!.ListRowsAsync(tenantId, [day], cancellationToken);
        foreach (var row in UsageRollupFold.Ordered(rows))
        {
            yield return new RollupExportRow(row, rolled.RolledAt, rolled.SchemaVersion);
        }
    }

    private static DateTimeOffset StartOf(DateOnly day) => new(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    private static bool SameInstant(DateTimeOffset? left, DateTimeOffset? right)
        => left is null
            ? right is null
            : right is not null && left.Value.UtcTicks / TimeSpan.TicksPerMillisecond == right.Value.UtcTicks / TimeSpan.TicksPerMillisecond;
}

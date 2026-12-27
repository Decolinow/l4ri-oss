using Lari.AI.Analytics.Parquet.Application;
using Lari.AI.Analytics.Parquet.Configuration;
using Lari.AI.Analytics.Parquet.Manifest;
using Lari.AI.Analytics.Parquet.Tests.Writers;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Shared.Concurrency;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Storage.Application;
using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Local.Configuration;
using Lari.AI.Storage.Local.Infrastructure;
using Lari.AI.Storage.Ports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Analytics.Parquet.Tests.Application;

internal sealed class FakeClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;

    public override DateTimeOffset GetUtcNow() => Now;
}

internal sealed class FakeResolver(Func<string, IObjectStorage> storageOf) : IStorageUsageResolver
{
    public List<(string Usage, string Tenant)> Calls { get; } = [];

    public Task<IObjectStorage> ResolveAsync(string usage, string tenantId, CancellationToken cancellationToken = default)
    {
        Calls.Add((usage, tenantId));
        return Task.FromResult(storageOf(tenantId));
    }
}

/// <summary>Wraps a storage and throws on the Nth put (1-based), counting every put.</summary>
internal sealed class FlakyStorage(IObjectStorage inner, int failOnPut = 0) : IObjectStorage
{
    public int Puts { get; private set; }

    public int FailOnPut { get; set; } = failOnPut;

    public string ProviderName => inner.ProviderName;

    /// <summary>Runs before each put with the key about to be stored (to look at the storage at that moment).</summary>
    public Func<string, Task>? BeforePut { get; set; }

    public async Task<string> PutAsync(StoredObject obj, CancellationToken cancellationToken = default)
    {
        if (BeforePut is { } hook) await hook(obj.Key);
        return Count() ? await inner.PutAsync(obj, cancellationToken) : throw new IOException("The provider is down.");
    }

    public async Task<string> PutAsync(Stream content, string key, string contentType, long sizeBytes, string? fileName = null, CancellationToken cancellationToken = default)
    {
        if (BeforePut is { } hook) await hook(key);
        return Count() ? await inner.PutAsync(content, key, contentType, sizeBytes, fileName, cancellationToken) : throw new IOException("The provider is down.");
    }

    private bool Count()
    {
        Puts++;
        return FailOnPut == 0 || Puts != FailOnPut;
    }

    public Task<StoredObject?> GetAsync(string key, CancellationToken cancellationToken = default) => inner.GetAsync(key, cancellationToken);

    public Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default) => inner.DeleteAsync(key, cancellationToken);

    public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default) => inner.ExistsAsync(key, cancellationToken);

    public Task<IReadOnlyCollection<string>> ListAsync(string? prefix = null, CancellationToken cancellationToken = default) => inner.ListAsync(prefix, cancellationToken);
}

internal sealed class FakeLocks : IDistributedLockService
{
    public bool Busy { get; set; }

    public bool RenewFails { get; set; }

    public List<string> Keys { get; } = [];

    public int Released { get; private set; }

    public Task<IDistributedLockHandle?> AcquireLockAsync(string resourceKey, TimeSpan? expiry = null, CancellationToken cancellationToken = default)
    {
        Keys.Add(resourceKey);
        return Task.FromResult<IDistributedLockHandle?>(Busy ? null : new Handle(resourceKey, this));
    }

    private sealed class Handle(string key, FakeLocks owner) : IDistributedLockHandle
    {
        public string ResourceKey => key;

        public string OwnerToken => "owner";

        public TimeSpan Expiry => TimeSpan.FromMinutes(30);

        public Task<bool> RenewAsync(CancellationToken cancellationToken = default) => Task.FromResult(!owner.RenewFails);

        public Task ReleaseAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void Dispose() => owner.Released++;

        public ValueTask DisposeAsync()
        {
            owner.Released++;
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>A ledger store that runs a callback after it handed out a page (a row that arrives while the day is being read).</summary>
internal sealed class HookedLedger(InMemoryEmbeddingUsageStore inner) : IEmbeddingUsageStore
{
    public Func<ValueTask>? AfterPage { get; set; }

    public ValueTask RecordAsync(EmbeddingUsageRecord record, CancellationToken cancellationToken = default) => inner.RecordAsync(record, cancellationToken);

    public ValueTask<IReadOnlyList<EmbeddingUsageRecord>> ListAsync(
        string tenantId, string? userId = null, string? agentId = null, DateTimeOffset? since = null, DateTimeOffset? until = null, int limit = 5000, CancellationToken cancellationToken = default)
        => inner.ListAsync(tenantId, userId, agentId, since, until, limit, cancellationToken);

    public async ValueTask<IReadOnlyList<EmbeddingUsageRecord>> ListPageAsync(
        string tenantId, DateTimeOffset? since, DateTimeOffset? until, UsagePageCursor? after, int pageSize, CancellationToken cancellationToken = default)
    {
        var page = await ((IEmbeddingUsageStore)inner).ListPageAsync(tenantId, since, until, after, pageSize, cancellationToken);
        if (AfterPage is { } hook)
        {
            AfterPage = null;
            await hook();
        }

        return page;
    }

    public ValueTask<IReadOnlyList<UsageDayCount>> CountByDayAsync(string tenantId, DateTimeOffset since, DateTimeOffset untilExclusive, CancellationToken cancellationToken = default)
        => ((IEmbeddingUsageStore)inner).CountByDayAsync(tenantId, since, untilExclusive, cancellationToken);

    public ValueTask<UsageLedgerBounds?> GetBoundsAsync(string tenantId, CancellationToken cancellationToken = default)
        => ((IEmbeddingUsageStore)inner).GetBoundsAsync(tenantId, cancellationToken);
}

/// <summary>An export of tenant <c>t1</c> against in-memory stores and a local folder, with a fake clock at 2026-11-27 10:00 UTC (the last closed day is 2026-11-26).</summary>
internal sealed class ExportWorld : IDisposable
{
    public const string Tenant = "t1";
    public const string Secret = "0123456789abcdef0123456789abcdef";

    public static readonly DateOnly Day = new(2026, 11, 25);
    public static readonly DateTimeOffset RolledAt = new(2026, 11, 26, 1, 0, 0, TimeSpan.Zero);

    public ExportWorld(Action<UsageExportOptions>? configure = null, int failOnPut = 0)
    {
        Root = Path.Combine(Path.GetTempPath(), "lari-export-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
        Local = new LocalFileObjectStorage(Microsoft.Extensions.Options.Options.Create(new LocalStorageOptions { RootPath = Path.Combine(Root, "storage") }));
        Storage = new FlakyStorage(Local, failOnPut);
        Resolver = new FakeResolver(_ => Storage);
        Clock = new FakeClock(new DateTimeOffset(2026, 11, 27, 10, 0, 0, TimeSpan.Zero));
        Options = new UsageExportOptions { Enabled = true, UserKeySecret = Secret, TempPath = Path.Combine(Root, "tmp"), GraceMinutes = 60 };
        configure?.Invoke(Options);
        Ledger = new InMemoryEmbeddingUsageStore();
        Hooked = new HookedLedger(Ledger);
        Generation = new InMemoryGenerationUsageStore();
        Rollups = new InMemoryUsageRollupStore();
        State = new InMemoryUsageExportStateStore();
        Modules = new InMemoryModuleEnablementStore();
    }

    public string Root { get; }

    public LocalFileObjectStorage Local { get; }

    public FlakyStorage Storage { get; set; }

    public FakeResolver Resolver { get; }

    public FakeClock Clock { get; }

    public UsageExportOptions Options { get; }

    public InMemoryEmbeddingUsageStore Ledger { get; }

    public HookedLedger Hooked { get; }

    public InMemoryGenerationUsageStore Generation { get; }

    public InMemoryUsageRollupStore Rollups { get; }

    public InMemoryUsageExportStateStore State { get; }

    public InMemoryModuleEnablementStore Modules { get; }

    public FakeLocks? Locks { get; set; }

    public bool EnableModule { get; set; } = true;

    public UsageExportService Service()
    {
        if (EnableModule)
        {
            Modules.UpsertAsync(new ModuleEnablementRecord(Tenant, UsageExportServiceExtensions.ModuleName, true, Clock.Now, "test"), CancellationToken.None).AsTask().GetAwaiter().GetResult();
        }

        return new UsageExportService(State, Resolver, Options, Hooked, Generation, Rollups, Modules, Locks, Clock);
    }

    public async Task<EmbeddingUsageRecord> AddLedgerAsync(
        DateOnly day, int index, string tenant = Tenant, string? userId = "alice", int tokens = 100, decimal? cost = 0.5m)
    {
        var row = new EmbeddingUsageRecord(
            Guid.Parse($"00000000-0000-0000-0000-{index:D12}"), tenant, EmbeddingUsagePurpose.ChatCompletion, tokens, UserId: userId, ModuleName: "anthropic",
            Model: "m", Cost: cost, Timestamp: new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).AddSeconds(index + 1),
            InputTokens: tokens, OutputTokens: 0);
        await Ledger.RecordAsync(row, TestContext.Current.CancellationToken);
        return row;
    }

    public async Task AddGenerationAsync(DateOnly day, int index, string tenant = Tenant)
        => await Generation.RecordAsync(
            new GenerationUsageRecord(
                Guid.Parse($"10000000-0000-0000-0000-{index:D12}"), tenant, new GenerationUsageLineItem("image:per_image", "fal", 1m, 0.04m, 0.04m),
                UserId: "bob", Timestamp: new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).AddSeconds(index + 1)),
            TestContext.Current.CancellationToken);

    public async Task RollDayAsync(DateOnly day, int rows = 2, DateTimeOffset? rolledAt = null, string tenant = Tenant)
    {
        var list = Enumerable.Range(0, rows).Select(i => new UsageRollupRow(
            tenant, day, UsageRollupKind.Ledger, "alice", "a" + i, "anthropic", "m", (int)EmbeddingUsagePurpose.ChatCompletion, string.Empty, string.Empty, "USD",
            new UsageMeasures(Calls: 1 + i, Tokens: 100, Cost: 0.5m))).ToArray();
        await Rollups.ReplaceDayAsync(new UsageRollupDay(tenant, day, UsageRollupSchema.Current, rows, 0, rolledAt ?? RolledAt, list), TestContext.Current.CancellationToken);
    }

    public async Task<byte[]> ReadAsync(string key)
        => (await Local.GetAsync(key, TestContext.Current.CancellationToken))?.Content ?? throw new InvalidOperationException($"No object '{key}'.");

    public async Task<ParquetFileReader> ReadParquetAsync(string key)
        => await ParquetFileReader.ReadAsync(await ReadAsync(key), TestContext.Current.CancellationToken);

    public async Task<UsageExportManifest> ManifestAsync(DateOnly day)
        => UsageExportManifestJson.TryParse(await ReadAsync($"usage/v1/_manifest/date={day:yyyy-MM-dd}.json")) ?? throw new InvalidOperationException("Bad manifest.");

    public async Task<string[]> KeysAsync()
        => (await Local.ListAsync(null, TestContext.Current.CancellationToken)).Order(StringComparer.Ordinal).ToArray();

    public async Task<Dictionary<string, string>> HashesAsync()
    {
        var map = new Dictionary<string, string>();
        foreach (var key in await KeysAsync())
        {
            map[key] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(await ReadAsync(key)));
        }

        return map;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

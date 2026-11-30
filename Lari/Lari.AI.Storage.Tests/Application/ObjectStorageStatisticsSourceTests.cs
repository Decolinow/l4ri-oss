using Lari.AI.Core.Status.Domain;
using Lari.AI.Storage.Application;
using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Infrastructure;
using Lari.AI.Storage.Ports;
using Lari.AI.Storage.Tests.Support;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Storage.Tests.Application;

/// <summary>The object storage card, through the real provider registry (which wraps every provider in the base-path decorator).</summary>
public sealed class ObjectStorageStatisticsSourceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>An in-memory provider that also reports statistics (the capability a real provider has).</summary>
    private sealed class CountingStorage(string name) : IObjectStorage, IObjectStorageStatistics
    {
        private readonly InMemoryObjectStorage _inner = new(name);
        private readonly Dictionary<string, long> _sizes = new(StringComparer.Ordinal);

        public string ProviderName => name;

        public int Calls { get; private set; }

        public bool Fail { get; set; }

        public async Task<string> PutAsync(StoredObject obj, CancellationToken cancellationToken = default)
        {
            _sizes[obj.Key] = obj.Content.Length;
            return await _inner.PutAsync(obj, cancellationToken);
        }

        public Task<StoredObject?> GetAsync(string key, CancellationToken cancellationToken = default) => _inner.GetAsync(key, cancellationToken);

        public Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default) => _inner.DeleteAsync(key, cancellationToken);

        public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default) => _inner.ExistsAsync(key, cancellationToken);

        public Task<IReadOnlyCollection<string>> ListAsync(string? prefix = null, CancellationToken cancellationToken = default) => _inner.ListAsync(prefix, cancellationToken);

        public Task<ObjectStorageStatistics> GetStatisticsAsync(string? prefix, int maxObjects, CancellationToken cancellationToken = default)
        {
            Calls++;
            if (Fail)
            {
                throw new InvalidOperationException("bucket secret-bucket at https://user:pw@host failed");
            }

            var matching = _sizes.Where(pair => prefix is null || pair.Key.StartsWith(prefix, StringComparison.Ordinal)).Take(maxObjects + 1).ToList();
            var truncated = matching.Count > maxObjects;
            var counted = matching.Take(maxObjects).ToList();
            return Task.FromResult(new ObjectStorageStatistics(counted.Count, counted.Sum(pair => pair.Value), truncated));
        }
    }

    private static StorageStatisticsContext Host() => new("default", true, DateTimeOffset.UtcNow, new StatusThresholds(), IncludeTenant: false);

    private static IConfiguration Config(params (string Key, string Value)[] settings)
        => new ConfigurationBuilder().AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value))).Build();

    private static StorageProviderRegistry Registry(IEnumerable<IObjectStorage> providers, params (string Key, string Value)[] settings)
        => new(providers, TestLayout.Options(settings));

    [Fact]
    public async Task ReportsTheUsagesThatResolveToTheProvider()
    {
        var local = new CountingStorage("storage-local");
        var s3 = new CountingStorage("storage-s3");
        var registry = Registry([local, s3]);
        var source = new ObjectStorageStatisticsSource(
            registry,
            Config(("Modules:storage:Bindings:generated-media", "storage-s3"), ("Modules:storage:Bindings:SocialMedia", "storage-s3")));

        var card = await source.CollectAsync(Host(), Ct);

        var rows = card.Tables.Single().Rows;
        var s3Row = rows.Single(row => (string)row["provider"]! == "storage-s3");
        var localRow = rows.Single(row => (string)row["provider"]! == "storage-local");
        var s3Usages = ((string)s3Row["usages"]!).Split(", ");
        Assert.Contains("generated-media", s3Usages);
        Assert.Contains("social-media", s3Usages);
        Assert.DoesNotContain("generated-media", ((string)localRow["usages"]!).Split(", "));
        Assert.Contains("agent-files", ((string)localRow["usages"]!).Split(", "));
    }

    [Fact]
    public async Task CountsTheFilesAndBytesThroughTheBasePathDecorator()
    {
        var local = new CountingStorage("storage-local");
        var registry = Registry([local], ("Modules:storage:local:BasePath", "lari/prod"));
        var through = registry.TryGet("storage-local")!;
        await through.PutAsync(new StoredObject("a/one.bin", new byte[10], "application/octet-stream", 10), Ct);
        await through.PutAsync(new StoredObject("a/two.bin", new byte[5], "application/octet-stream", 5), Ct);
        // An object outside the base path is not this layout's and is not counted.
        await local.PutAsync(new StoredObject("other/stray.bin", new byte[100], "application/octet-stream", 100), Ct);
        var source = new ObjectStorageStatisticsSource(registry, Config());

        var card = await source.CollectAsync(Host(), Ct);

        Assert.Equal(2d, card.Totals.Single(metric => metric.Key == "files").Value);
        Assert.Equal(15d, card.Totals.Single(metric => metric.Key == "bytes").Value);
    }

    [Fact]
    public async Task TheLayoutMarkerIsNotCountedAsAnObject()
    {
        var local = new CountingStorage("storage-local");
        await local.PutAsync(new StoredObject("lari/prod/" + StorageLayoutMarker.FileName, new byte[40], "application/json", 40), Ct);
        var registry = Registry([local], ("Modules:storage:local:BasePath", "lari/prod"));
        await registry.TryGet("storage-local")!.PutAsync(new StoredObject("a.bin", new byte[7], "application/octet-stream", 7), Ct);

        var card = await new ObjectStorageStatisticsSource(registry, Config()).CollectAsync(Host(), Ct);

        Assert.Equal(1d, card.Totals.Single(metric => metric.Key == "files").Value);
        Assert.Equal(7d, card.Totals.Single(metric => metric.Key == "bytes").Value);
    }

    [Fact]
    public async Task ANonSupportingProviderIsNotSupportedNotAnError()
    {
        var registry = Registry([new InMemoryObjectStorage("storage-local")]);

        var card = await new ObjectStorageStatisticsSource(registry, Config()).CollectAsync(Host(), Ct);

        Assert.Equal(StorageSourceState.Ok, card.State);
        Assert.Equal("not supported", card.Tables.Single().Rows.Single()["status"]);
        Assert.Null(card.Tables.Single().Rows.Single()["files"]);
        Assert.Contains("not supported", card.Note, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheCapTruncatesAndSaysSo()
    {
        var local = new CountingStorage("storage-local");
        for (var i = 0; i < 5; i++)
        {
            await local.PutAsync(new StoredObject($"k{i}", new byte[1], "application/octet-stream", 1), Ct);
        }

        var card = await new ObjectStorageStatisticsSource(Registry([local]), Config(), maxObjects: 3).CollectAsync(Host(), Ct);

        Assert.True(card.Tables.Single().Truncated);
        Assert.Equal("truncated", card.Tables.Single().Rows.Single()["status"]);
        Assert.Equal(3d, card.Totals.Single(metric => metric.Key == "files").Value);
    }

    [Fact]
    public async Task AFailingProviderIsAnUnavailableRowWithoutTheDriverMessage()
    {
        var failing = new CountingStorage("storage-s3") { Fail = true };
        var good = new CountingStorage("storage-local");

        var card = await new ObjectStorageStatisticsSource(Registry([good, failing]), Config()).CollectAsync(Host(), Ct);

        Assert.Equal(StorageSourceState.Partial, card.State);
        Assert.Equal("unavailable", card.Tables.Single().Rows.Single(row => (string)row["provider"]! == "storage-s3")["status"]);
        Assert.DoesNotContain("secret-bucket", System.Text.Json.JsonSerializer.Serialize(card), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheTenantPartHoldsNothing()
    {
        var source = new ObjectStorageStatisticsSource(Registry([new CountingStorage("storage-local")]), Config());

        var card = await source.CollectAsync(new StorageStatisticsContext("t", false, DateTimeOffset.UtcNow, new StatusThresholds()), Ct);

        Assert.Empty(card.Totals);
        Assert.Empty(card.Tables);
    }
}

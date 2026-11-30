using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Runtime.Agents.Files;
using Lari.AI.Runtime.Conversations.LargeInput;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Runtime.Tests.Conversations.LargeInput;

/// <summary>The large input store counts through the quota store it is given (the durable one of a replicated host) and the option that selects it.</summary>
public sealed class LargeInputQuotaWiringTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "l4ri-quota-wiring", Guid.NewGuid().ToString("N"));
    private readonly RecordingQuotaStore _quota = new();
    private readonly Clock _clock = new(new DateTimeOffset(2026, 11, 25, 12, 0, 0, TimeSpan.Zero));
    private readonly LocalLargeInputStore _store;

    public LargeInputQuotaWiringTests()
    {
        Directory.CreateDirectory(_root);
        _store = new LocalLargeInputStore(
            new LocalAgentWorkspaceDirectory(_root),
            new ChatInputOptions { MaxLargeInputFilesPerSession = 7, MaxLargeInputBytesPerSession = 3L * 1024 * 1024, MaxLargeInputBytesPerUser = 9L * 1024 * 1024 },
            _clock,
            quota: _quota);
    }

    public void Dispose()
    {
        if (!Directory.Exists(_root)) return;
        foreach (var file in Directory.GetFiles(_root, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_root, recursive: true);
    }

    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class RecordingQuotaStore : ILargeInputQuotaStore
    {
        public List<string> Calls { get; } = [];
        public LargeInputQuotaLimits? Limits { get; private set; }
        public LargeInputQuotaResult Answer { get; set; } = LargeInputQuotaResult.Allowed;

        public ValueTask<LargeInputQuotaResult> TryReserveAsync(string tenantId, string userId, string sessionId, long bytes, LargeInputQuotaLimits limits, CancellationToken cancellationToken = default)
        {
            Limits = limits;
            Calls.Add($"reserve {tenantId}/{userId}/{sessionId} {bytes}");
            return ValueTask.FromResult(Answer);
        }

        public ValueTask ReleaseAsync(string tenantId, string userId, string sessionId, long bytes, CancellationToken cancellationToken = default)
        {
            Calls.Add($"release {tenantId}/{userId}/{sessionId} {bytes}");
            return ValueTask.CompletedTask;
        }

        public ValueTask SetSessionUsageAsync(string tenantId, string userId, string sessionId, int files, long bytes, CancellationToken cancellationToken = default)
        {
            Calls.Add($"set {tenantId}/{userId}/{sessionId} {files} {bytes}");
            return ValueTask.CompletedTask;
        }

        public ValueTask DeleteSessionAsync(string tenantId, string userId, string sessionId, CancellationToken cancellationToken = default)
        {
            Calls.Add($"delete {tenantId}/{userId}/{sessionId}");
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task Save_ReservesWithTheConfiguredCaps_AndWritesNoUsageFile()
    {
        var session = Guid.NewGuid().ToString();

        var saved = await _store.SaveAsync("hello", "tenant-a", "user-1", session, TestContext.Current.CancellationToken);

        Assert.Equal($"reserve tenant-a/user-1/{session} {saved.Bytes}", Assert.Single(_quota.Calls));
        Assert.Equal(new LargeInputQuotaLimits(7, 3L * 1024 * 1024, 9L * 1024 * 1024), _quota.Limits);
        Assert.Empty(Directory.GetFiles(_root, "usage.json", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task ARefusedReservation_BecomesTheQuotaException_WithTheCapOfTheStore()
    {
        _quota.Answer = LargeInputQuotaResult.Refused(LargeInputQuotaKeys.BytesPerUser, 9_437_184, 9_000_000);

        var exception = await Assert.ThrowsAsync<LargeInputQuotaExceededException>(
            () => _store.SaveAsync("hello", "tenant-a", "user-1", Guid.NewGuid().ToString(), TestContext.Current.CancellationToken));

        Assert.Equal(LargeInputQuotaKeys.BytesPerUser, exception.Cap);
        Assert.Equal(9_437_184, exception.Limit);
        Assert.Equal(9_000_000, exception.Used);
        Assert.Empty(Directory.GetFiles(_root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task DeletingAMessage_HandsTheRecountToTheStore()
    {
        var session = Guid.NewGuid().ToString();
        var kept = await _store.SaveAsync("keep this", "tenant-a", "user-1", session, TestContext.Current.CancellationToken);
        var removed = await _store.SaveAsync("remove this", "tenant-a", "user-1", session, TestContext.Current.CancellationToken);
        _quota.Calls.Clear();

        Assert.True(await _store.DeleteAsync(removed.FileId, "tenant-a", "user-1", session, TestContext.Current.CancellationToken));

        Assert.Equal($"set tenant-a/user-1/{session} 1 {kept.Bytes}", Assert.Single(_quota.Calls));
    }

    [Fact]
    public async Task TheRetentionSweep_ForgetsTheSessionByItsRawIds()
    {
        var session = Guid.NewGuid().ToString();
        await _store.SaveAsync("old", "tenant-a", "user-1", session, TestContext.Current.CancellationToken);
        _quota.Calls.Clear();
        _clock.Advance(TimeSpan.FromDays(31));

        var deleted = await _store.CleanupExpiredAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1, deleted);
        Assert.Contains($"set tenant-a/user-1/{session} 0 0", _quota.Calls);
        Assert.Contains($"delete tenant-a/user-1/{session}", _quota.Calls);
    }

    [Fact]
    public async Task DeletingASession_ForgetsIt()
    {
        var session = Guid.NewGuid().ToString();
        await _store.SaveAsync("one", "tenant-a", "user-1", session, TestContext.Current.CancellationToken);
        _quota.Calls.Clear();

        Assert.Equal(1, await _store.DeleteSessionAsync("tenant-a", "user-1", session, TestContext.Current.CancellationToken));

        Assert.Equal($"delete tenant-a/user-1/{session}", Assert.Single(_quota.Calls));
    }

    [Theory]
    [InlineData(null, LargeInputQuotaStoreMode.Auto)]
    [InlineData("auto", LargeInputQuotaStoreMode.Auto)]
    [InlineData("LOCAL", LargeInputQuotaStoreMode.Local)]
    [InlineData(" durable ", LargeInputQuotaStoreMode.Durable)]
    public void TheQuotaStoreOption_IsRead(string? value, LargeInputQuotaStoreMode expected)
    {
        var values = new Dictionary<string, string?> { ["Lari:Chat:QuotaStore"] = value };

        var options = ChatInputOptions.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(values).Build());

        Assert.Equal(expected, options.QuotaStore);
    }

    [Theory]
    [InlineData("redis")]
    [InlineData("7")]
    public void AnUnknownQuotaStore_IsAConfigurationError_NamingTheKey(string value)
    {
        var values = new Dictionary<string, string?> { ["Lari:Chat:QuotaStore"] = value };

        var failure = Assert.Throws<InvalidOperationException>(
            () => ChatInputOptions.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(values).Build()));

        Assert.Contains("Lari:Chat:QuotaStore", failure.Message, StringComparison.Ordinal);
    }
}

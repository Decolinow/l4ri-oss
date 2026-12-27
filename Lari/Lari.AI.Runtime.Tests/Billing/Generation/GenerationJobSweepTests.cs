using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Runtime.Billing.Generation;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Generation;

/// <summary>Pending jobs keep their quantity and their encrypted provider data until they close or expire, are priced while pending, and are swept.</summary>
public sealed class GenerationJobSweepTests
{
    private const string Tenant = "tenant-1";
    private const string Secret = "https://signed.example/status?sig=abc";
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class ReversingEncryption : ISecretEncryptionService
    {
        public (string EncryptedValue, string Iv) Encrypt(string plainText)
            => (Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(new string(plainText.Reverse().ToArray()))), "iv");

        public string Decrypt(string encryptedValue, string iv)
            => new(System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(encryptedValue)).Reverse().ToArray());
    }

    private sealed class FakeVideoProvider(GenerationJobState state, bool canFetch = true) : IVideoGenerationClientProvider
    {
        public List<GenerationJobHandle> Statuses { get; } = [];

        public List<GenerationJobHandle> Fetches { get; } = [];

        public GenerationJobState State { get; set; } = state;

        public ValueTask<IVideoGenerationClient?> GetClientAsync(string? name, string? tenantId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IVideoGenerationClient?>(canFetch ? new Client(this) : null);

        public IReadOnlyList<string> GetRegisteredClientNames() => ["acme-media"];

        private sealed class Client(FakeVideoProvider owner) : IVideoGenerationClient, IAsyncGenerationClient<VideoGenerationRequest, VideoGenerationResult>
        {
            public Task<VideoGenerationResult> GenerateAsync(VideoGenerationRequest request, CancellationToken cancellationToken = default)
                => throw new NotSupportedException();

            public Task<GenerationJobHandle> SubmitAsync(VideoGenerationRequest request, string? idempotencyKey = null, CancellationToken cancellationToken = default)
                => throw new NotSupportedException();

            public Task<GenerationJobStatus> GetStatusAsync(GenerationJobHandle handle, CancellationToken cancellationToken = default)
            {
                owner.Statuses.Add(handle);
                return Task.FromResult(new GenerationJobStatus(owner.State));
            }

            public Task<VideoGenerationResult> GetResultAsync(GenerationJobHandle handle, CancellationToken cancellationToken = default)
            {
                owner.Fetches.Add(handle);
                return Task.FromResult(new VideoGenerationResult(new GeneratedVideo([1], "video/mp4", 4), "acme-media", "clip"));
            }
        }
    }

    private static GenerationJobRecord Pending(string id, DateTimeOffset submitted, ISecretEncryptionService? encryption = null, DateTimeOffset? expires = null)
    {
        var protectedData = encryption is null
            ? null
            : new GenerationJobProviderDataProtector(encryption).Protect(new Dictionary<string, string> { ["statusUrl"] = Secret });
        return new GenerationJobRecord(
            Tenant, "acme-media", id, "video", "clip", 0, submitted, Quantity: 8m,
            ProtectedProviderData: protectedData?.CipherText, ProviderDataIv: protectedData?.Iv, ExpiresAt: expires);
    }

    private static GenerationJobSweepService Sweep(
        InMemoryGenerationJobLedger ledger, FakeVideoProvider provider, Clock clock, ISecretEncryptionService? encryption = null)
    {
        var services = new ServiceCollection().AddSingleton<IVideoGenerationClientProvider>(provider).BuildServiceProvider();
        return new GenerationJobSweepService(
            ledger, services, new GenerationJobOptions(SweepEnabled: true, MinAge: TimeSpan.FromHours(1), UnknownAfter: TimeSpan.FromHours(24)),
            encryption, clock);
    }

    [Fact]
    public async Task ASubmittedJobKeepsItsQuantityAndItsProviderDataOnlyEncrypted()
    {
        var ledger = new InMemoryGenerationJobLedger();
        var recorder = new Mock<IGenerationUsageRecorder>();
        var capture = new DefaultGenerationUsageCapture(recorder.Object, jobs: ledger, encryption: new ReversingEncryption());
        var data = new Dictionary<string, string> { ["statusUrl"] = Secret };
        var submitted = Pending("job-1", DateTimeOffset.UtcNow) with { ProtectedProviderData = null, ProviderDataIv = null };

        await capture.JobSubmittedAsync(submitted, data);

        var stored = await ledger.GetAsync(Tenant, "acme-media", "job-1", Ct);
        Assert.Equal(8m, stored!.Quantity);
        Assert.NotNull(stored.ProtectedProviderData);
        Assert.DoesNotContain("signed.example", stored.ProtectedProviderData);
        Assert.NotNull(stored.ExpiresAt);
        Assert.Equal(Secret, new GenerationJobProviderDataProtector(new ReversingEncryption()).Unprotect(stored)!["statusUrl"]);
    }

    [Fact]
    public async Task WithoutAnEncryptionServiceTheProviderDataIsNotStored()
    {
        var ledger = new InMemoryGenerationJobLedger();
        var capture = new DefaultGenerationUsageCapture(new Mock<IGenerationUsageRecorder>().Object, jobs: ledger);

        await capture.JobSubmittedAsync(Pending("job-1", DateTimeOffset.UtcNow), new Dictionary<string, string> { ["statusUrl"] = Secret });

        var stored = await ledger.GetAsync(Tenant, "acme-media", "job-1", Ct);
        Assert.Null(stored!.ProtectedProviderData);
        Assert.Equal(8m, stored.Quantity);
    }

    [Fact]
    public async Task TheProviderDataExpiresWithTheJobAndIsDroppedWhenTheJobCloses()
    {
        var clock = new Clock(Start);
        var ledger = new InMemoryGenerationJobLedger(clock);
        var encryption = new ReversingEncryption();
        await ledger.RegisterAsync(Pending("expiring", Start, encryption, expires: Start.AddHours(1)), Ct);
        await ledger.RegisterAsync(Pending("closing", Start, encryption, expires: Start.AddHours(10)), Ct);

        Assert.NotNull((await ledger.GetAsync(Tenant, "acme-media", "expiring", Ct))!.ProtectedProviderData);
        clock.Now = Start.AddHours(2);
        Assert.Null((await ledger.GetAsync(Tenant, "acme-media", "expiring", Ct))!.ProtectedProviderData);
        Assert.Equal(1, await ledger.ClearExpiredProviderDataAsync(clock.Now, Ct));

        Assert.True(await ledger.CloseAsync(Tenant, "acme-media", "closing", GenerationJobLedgerState.Failed, clock.Now, Ct));
        var closed = (await ledger.GetAsync(Tenant, "acme-media", "closing", Ct))!;
        Assert.Equal((GenerationJobLedgerState.Failed, (string?)null), (closed.State, closed.ProtectedProviderData));
        Assert.Equal(0, await ledger.ClearExpiredProviderDataAsync(clock.Now, Ct));
    }

    [Fact]
    public async Task APendingJobIsPricedWithThePriceInForceAndItsQuantity()
    {
        var ledger = new InMemoryGenerationJobLedger();
        await ledger.RegisterAsync(Pending("job-1", Start), Ct);
        await ledger.RegisterAsync(Pending("job-2", Start) with { Quantity = null }, Ct);
        MediaUsageMeasure? seen = null;
        var costs = new Mock<IMediaCostService>();
        costs.Setup(item => item.CostAsync("video", "acme-media", "clip", It.IsAny<MediaUsageMeasure>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string?, MediaUsageMeasure, CancellationToken>((_, _, _, measure, _) => seen = measure)
            .ReturnsAsync(MediaCostResult.Priced(new MediaCost(
                [new GenerationUsageLineItem("video:per_second", "acme-media", 8m, 0.1m, 0.8m)], "USD", "catalog")));

        var listed = await new PendingGenerationJobCostService(ledger, costs.Object).ListAsync(Tenant, Start.AddHours(1), 10, Ct);

        Assert.Equal(8m, seen!.Seconds);
        Assert.Equal(0.8m, listed.Single(item => item.Job.ProviderRequestId == "job-1").Estimate.Cost!.TotalCost);
        Assert.False(listed.Single(item => item.Job.ProviderRequestId == "job-2").Estimate.IsPriced);
        Assert.All(listed, item => Assert.Null(item.Job.ProtectedProviderData));
    }

    [Fact]
    public async Task TheSweepFetchesAFinishedJobWithItsDecryptedHandleAndClosesIt()
    {
        var clock = new Clock(Start.AddHours(3));
        var ledger = new InMemoryGenerationJobLedger(clock);
        var encryption = new ReversingEncryption();
        await ledger.RegisterAsync(Pending("done", Start, encryption, Start.AddDays(3)), Ct);
        var provider = new FakeVideoProvider(GenerationJobState.Completed);

        var result = await Sweep(ledger, provider, clock, encryption).SweepAsync(Ct);

        Assert.Equal(1, result.Fetched);
        Assert.Equal(Secret, Assert.Single(provider.Fetches).ProviderData!["statusUrl"]);
        Assert.Equal(GenerationJobLedgerState.Fetched, (await ledger.GetAsync(Tenant, "acme-media", "done", Ct))!.State);
    }

    [Fact]
    public async Task TheSweepClosesAFailedJobAndLeavesAYoungUnfinishedOneAlone()
    {
        var clock = new Clock(Start.AddHours(3));
        var ledger = new InMemoryGenerationJobLedger(clock);
        await ledger.RegisterAsync(Pending("failed", Start), Ct);
        var failed = new FakeVideoProvider(GenerationJobState.Failed);
        Assert.Equal(1, (await Sweep(ledger, failed, clock).SweepAsync(Ct)).Failed);
        Assert.Equal(GenerationJobLedgerState.Failed, (await ledger.GetAsync(Tenant, "acme-media", "failed", Ct))!.State);

        await ledger.RegisterAsync(Pending("running", Start), Ct);
        var running = await Sweep(ledger, new FakeVideoProvider(GenerationJobState.InProgress), clock).SweepAsync(Ct);
        Assert.Equal(1, running.StillPending);
        Assert.Equal(GenerationJobLedgerState.Pending, (await ledger.GetAsync(Tenant, "acme-media", "running", Ct))!.State);
    }

    [Fact]
    public async Task AJobTheProviderCannotResolveBecomesUnknownOnlyAfterTheLimit()
    {
        var clock = new Clock(Start.AddHours(3));
        var ledger = new InMemoryGenerationJobLedger(clock);
        await ledger.RegisterAsync(Pending("lost", Start), Ct);
        var noClient = new FakeVideoProvider(GenerationJobState.InProgress, canFetch: false);

        Assert.Equal(1, (await Sweep(ledger, noClient, clock).SweepAsync(Ct)).StillPending);
        clock.Now = Start.AddHours(25);
        Assert.Equal(1, (await Sweep(ledger, noClient, clock).SweepAsync(Ct)).Unknown);
        Assert.Equal(GenerationJobLedgerState.Unknown, (await ledger.GetAsync(Tenant, "acme-media", "lost", Ct))!.State);
    }

    [Fact]
    public void TheSweepIsOffUnlessItIsConfigured()
    {
        Assert.False(new GenerationJobOptions().SweepEnabled);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Lari:Billing:GenerationJobs:Enabled"] = "true", ["Lari:Billing:GenerationJobs:MinAgeMinutes"] = "30" })
            .Build();

        var options = GenerationJobOptions.FromConfiguration(configuration);

        Assert.True(options.SweepEnabled);
        Assert.Equal(TimeSpan.FromMinutes(30), options.EffectiveMinAge);
        Assert.False(GenerationJobOptions.FromConfiguration(new ConfigurationBuilder().Build()).SweepEnabled);
    }
}

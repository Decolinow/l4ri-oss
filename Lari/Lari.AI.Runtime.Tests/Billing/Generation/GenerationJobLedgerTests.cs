using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Runtime.Billing.Generation;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Generation;

/// <summary>A submitted job is written to the job ledger, so another instance can cost its result and a job nobody fetches stays visible.</summary>
public sealed class GenerationJobLedgerTests
{
    private const string Tenant = "tenant-1";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FakeVideoJobs : IVideoGenerationClient, IAsyncGenerationClient<VideoGenerationRequest, VideoGenerationResult>
    {
        public Task<VideoGenerationResult> GenerateAsync(VideoGenerationRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new VideoGenerationResult(new GeneratedVideo([1], "video/mp4", request.DurationSeconds), "acme-media", "clip"));

        public Task<GenerationJobHandle> SubmitAsync(VideoGenerationRequest request, string? idempotencyKey = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new GenerationJobHandle("job-1", "acme-media", "clip"));

        public Task<GenerationJobStatus> GetStatusAsync(GenerationJobHandle handle, CancellationToken cancellationToken = default)
            => Task.FromResult(new GenerationJobStatus(GenerationJobState.Completed));

        public Task<VideoGenerationResult> GetResultAsync(GenerationJobHandle handle, CancellationToken cancellationToken = default)
            => GenerateAsync(new VideoGenerationRequest("x", [], 4), cancellationToken);
    }

    private static (IAsyncGenerationClient<VideoGenerationRequest, VideoGenerationResult> Client, List<MediaUsageMeasure> Measures) Instance(
        InMemoryGenerationJobLedger ledger)
    {
        var measures = new List<MediaUsageMeasure>();
        var recorder = new Mock<IGenerationUsageRecorder>();
        recorder
            .Setup(item => item.RecordAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<MediaUsageMeasure>(),
                It.IsAny<GenerationUsageAttribution>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string?, MediaUsageMeasure, GenerationUsageAttribution, CancellationToken>(
                (_, _, _, measure, _, _) => measures.Add(measure))
            .ReturnsAsync(MediaCostResult.Unpriced("test"));
        var capture = new DefaultGenerationUsageCapture(recorder.Object, jobs: ledger);
        var wrapped = GenerationCostRecording.Wrap(new FakeVideoJobs(), capture, Tenant);
        return (Assert.IsAssignableFrom<IAsyncGenerationClient<VideoGenerationRequest, VideoGenerationResult>>(wrapped), measures);
    }

    [Fact]
    public async Task AJobSubmittedByOneInstanceIsCostedWithItsInputImagesWhenAnotherInstanceFetchesIt()
    {
        var ledger = new InMemoryGenerationJobLedger();
        var request = new VideoGenerationRequest(
            "clip", [new ReferenceAsset("a", "image/png"), new ReferenceAsset("b", "image/jpeg"), new ReferenceAsset("c", "audio/mpeg")], 4);
        var (sender, _) = Instance(ledger);
        var (fetcher, measures) = Instance(ledger);

        var handle = await sender.SubmitAsync(request, cancellationToken: Ct);
        await fetcher.GetResultAsync(handle, Ct);

        Assert.Equal(2, Assert.Single(measures).InputImages);
        var job = await ledger.GetAsync(Tenant, "acme-media", "job-1", Ct);
        Assert.Equal((GenerationJobLedgerState.Fetched, 2, "video"), (job!.State, job.InputImages, job.Kind));
    }

    [Fact]
    public async Task ASubmittedVideoJobRecordsTheSecondsItAskedFor()
    {
        var ledger = new InMemoryGenerationJobLedger();
        var (sender, _) = Instance(ledger);

        await sender.SubmitAsync(new VideoGenerationRequest("clip", [], 6), cancellationToken: Ct);

        Assert.Equal(6m, (await ledger.GetAsync(Tenant, "acme-media", "job-1", Ct))!.Quantity);
    }

    [Fact]
    public async Task AJobThatIsNeverFetchedStaysListedAsPending()
    {
        var ledger = new InMemoryGenerationJobLedger();
        var (sender, _) = Instance(ledger);

        await sender.SubmitAsync(new VideoGenerationRequest("clip", [], 4), cancellationToken: Ct);

        var pending = Assert.Single(await ledger.ListPendingAsync(Tenant, DateTimeOffset.UtcNow.AddMinutes(1), 10, Ct));
        Assert.Equal(("job-1", GenerationJobLedgerState.Pending), (pending.ProviderRequestId, pending.State));
        Assert.Empty(await ledger.ListPendingAsync(Tenant, DateTimeOffset.UtcNow.AddMinutes(-1), 10, Ct));
        Assert.Empty(await ledger.ListPendingAsync("other-tenant", DateTimeOffset.UtcNow.AddMinutes(1), 10, Ct));
    }

    [Fact]
    public async Task RegisteringTheSameJobTwiceKeepsTheFirstRecord()
    {
        var ledger = new InMemoryGenerationJobLedger();
        var first = new GenerationJobRecord(Tenant, "p", "j", "video", null, 1, DateTimeOffset.UtcNow);

        await ledger.RegisterAsync(first, Ct);
        await ledger.RegisterAsync(first with { InputImages = 9 }, Ct);

        Assert.Equal(1, (await ledger.GetAsync(Tenant, "p", "j", Ct))!.InputImages);
    }
}

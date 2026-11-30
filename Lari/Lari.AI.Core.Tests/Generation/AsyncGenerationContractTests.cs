using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Xunit;

namespace Lari.AI.Core.Tests.Generation;

public sealed class AsyncGenerationContractTests
{
    [Fact]
    public async Task AFakeClientCanBeDrivenThroughSubmitStatusAndFetch()
    {
        var first = new FakeAsyncClient();
        var request = new VideoGenerationRequest("a bicycle", [], 5);

        var handle = await first.SubmitAsync(request, "key-1", TestContext.Current.CancellationToken);

        Assert.Equal("job-1", handle.ProviderRequestId);
        Assert.Equal("fake", handle.ProviderName);
        var inProgress = await first.GetStatusAsync(handle, TestContext.Current.CancellationToken);
        var completed = await first.GetStatusAsync(handle, TestContext.Current.CancellationToken);
        Assert.Equal(GenerationJobState.InProgress, inProgress.State);
        Assert.Equal(GenerationJobState.Completed, completed.State);

        // A new instance stands for a restarted process: it only has the handle.
        var second = new FakeAsyncClient();
        var result = await second.GetResultAsync(handle, TestContext.Current.CancellationToken);

        Assert.Equal("video"u8.ToArray(), result.Video.Content);
        Assert.Equal(5, result.Video.DurationSeconds);
    }

    [Fact]
    public void VideoImageGenerationRequest_ImageUriDefaultsToNull()
    {
        var withoutUri = new VideoImageGenerationRequest("p", [1], "image/png", 5, "16:9");
        var withUri = new VideoImageGenerationRequest("p", [1], "image/png", 5, "16:9", "https://cdn.test/a.png");

        Assert.Null(withoutUri.ImageUri);
        Assert.Equal("https://cdn.test/a.png", withUri.ImageUri);
    }

    private sealed class FakeAsyncClient : IAsyncGenerationClient<VideoGenerationRequest, VideoGenerationResult>
    {
        private int _polls;

        public Task<GenerationJobHandle> SubmitAsync(
            VideoGenerationRequest request, string? idempotencyKey = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new GenerationJobHandle(
                "job-1", "fake", ProviderData: new Dictionary<string, string> { ["durationSeconds"] = request.DurationSeconds.ToString() }));

        public Task<GenerationJobStatus> GetStatusAsync(
            GenerationJobHandle handle, CancellationToken cancellationToken = default)
            => Task.FromResult(new GenerationJobStatus(
                ++_polls < 2 ? GenerationJobState.InProgress : GenerationJobState.Completed));

        public Task<VideoGenerationResult> GetResultAsync(
            GenerationJobHandle handle, CancellationToken cancellationToken = default)
            => Task.FromResult(new VideoGenerationResult(
                new GeneratedVideo("video"u8.ToArray(), "video/mp4", int.Parse(handle.ProviderData!["durationSeconds"])),
                handle.ProviderName));
    }
}

using Lari.Samples.Common;

namespace Lari.Samples.ThreadsPublishing.Tests;

public sealed class ThreadsPublishingTests
{
    [Fact(Timeout = 120000)]
    public async Task Publishes_reuses_the_container_and_never_retries_an_unclear_publish()
    {
        var report = await ThreadsPublishingApp.ExecuteAsync(
            new SampleConsole([], new StringWriter()), TestContext.Current.CancellationToken);

        Assert.Equal("9001", report.PostId);
        Assert.Equal("container_not_ready", report.NotReadyCode);
        Assert.True(report.NotReadyRetryable);
        Assert.Equal("9002", report.RetriedPostId);
        Assert.Equal(1, report.ContainersForRetriedPost);
        Assert.Equal("caption_too_long", report.TooLongCode);
        Assert.Equal("missing_idempotency_key", report.MissingKeyCode);
        Assert.False(report.ServerErrorRetryable);
        Assert.Equal(2, report.Posts);
    }

    [Fact(Timeout = 120000)]
    public async Task Two_runs_print_the_same_lines()
    {
        var first = new StringWriter();
        var second = new StringWriter();

        Assert.Equal(0, await ThreadsPublishingApp.RunAsync([], first, SampleMode.Offline, TestContext.Current.CancellationToken));
        Assert.Equal(0, await ThreadsPublishingApp.RunAsync([], second, SampleMode.Offline, TestContext.Current.CancellationToken));

        Assert.Equal(first.ToString(), second.ToString());
    }
}

using Lari.AI.Social.Domain;
using Lari.AI.Social.Ports;
using Lari.AI.Social.Threads.Infrastructure;
using Lari.AI.Social.Threads.Ports;
using Lari.Samples.Common;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.Samples.ThreadsPublishing;

/// <summary>What the publishing attempts returned and what the fake saw.</summary>
public sealed record ThreadsReport(
    string? PostId,
    string? NotReadyCode,
    bool NotReadyRetryable,
    string? RetriedPostId,
    int ContainersForRetriedPost,
    string? TooLongCode,
    string? MissingKeyCode,
    bool ServerErrorRetryable,
    int Posts);

/// <summary>Entry point of the sample. It has no real mode: the Threads API is always the in-process fake.</summary>
public static class ThreadsPublishingApp
{
    /// <summary>Runs the sample and returns the process exit code.</summary>
    public static async Task<int> RunAsync(string[] args, TextWriter output, SampleMode mode, CancellationToken cancellationToken)
    {
        var console = new SampleConsole(args, output);
        console.Banner("publishing to Threads", SampleMode.Offline);
        if (mode.IsReal)
        {
            console.Line("This sample has no real mode; nothing is ever published.");
        }

        await ExecuteAsync(console, cancellationToken);
        console.WriteResults();
        return 0;
    }

    /// <summary>Runs the publishing attempts against the fake.</summary>
    public static async Task<ThreadsReport> ExecuteAsync(SampleConsole console, CancellationToken cancellationToken)
    {
        using var api = new FakeThreadsApi();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Modules:threads:AccessToken"] = "synthetic-token",
            ["Modules:threads:UserId"] = "1234567890",
            ["Modules:threads:ContainerPollAttempts"] = "1",
            ["Modules:threads:ContainerPollIntervalSeconds"] = "0"
        }).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddThreads(configuration);
        // Configured after AddThreads, so the fake is the handler the client uses.
        services.AddHttpClient<IThreadsClient, ThreadsApiClient>().ConfigurePrimaryHttpMessageHandler(() => api);
        await using var provider = services.BuildServiceProvider();
        var publisher = provider.GetRequiredService<IContentPublisher>();

        Task<PublishResult> PublishAsync(string text, string? key)
            => publisher.PublishAsync(
                new PublishableContent("threads", text, [], IdempotencyKey: key, TenantId: SampleHostDefaults.TenantId),
                cancellationToken);

        console.Step("A text post goes through container, status and publish");
        var first = await PublishAsync("Our new catalogue is out.", "launch-1");
        console.Line($"success: {first.IsSuccess}, post id: {first.ExternalPostId}");
        foreach (var line in api.Requests)
        {
            console.Line("  " + line);
        }

        console.Step("A post still processing is retried with the same key and container");
        api.PendingStatusReads = 1;
        var before = api.Containers;
        var notReady = await PublishAsync("Second post.", "launch-2");
        console.Line($"first attempt  -> {notReady.ErrorCode}, retryable: {notReady.Retryable}");
        var retried = await PublishAsync("Second post.", "launch-2");
        var containers = api.Containers - before;
        console.Line($"second attempt -> success: {retried.IsSuccess}, containers created: {containers}");

        console.Step("Refusals before any request, and an unclear publish");
        var requests = api.Requests.Count;
        var tooLong = await PublishAsync(new string('a', 501), "launch-3");
        var missingKey = await PublishAsync("No key.", null);
        console.Line($"501 characters -> {tooLong.ErrorCode}; no key -> {missingKey.ErrorCode}; requests sent: {api.Requests.Count - requests}");
        api.FailNextPublish = true;
        var failed = await PublishAsync("Third post.", "launch-4");
        console.Line($"500 on publish -> {failed.ErrorCode}, retryable: {failed.Retryable}");
        console.Line($"Posts that went out: {api.Posts}");

        var report = new ThreadsReport(
            first.ExternalPostId, notReady.ErrorCode, notReady.Retryable, retried.ExternalPostId, containers,
            tooLong.ErrorCode, missingKey.ErrorCode, failed.Retryable, api.Posts);
        console.Result("report", report);
        return report;
    }
}

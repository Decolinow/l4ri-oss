using System.Globalization;
using System.Net;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.LiveSuites;
using Lari.AI.Providers.Runway.Configuration;
using Lari.AI.Providers.Runway.Video;
using Lari.AI.Testing.Http;
using Xunit;

namespace Lari.AI.Providers.Runway.Tests.Live;

/// <summary>Step names of the Runway live suite.</summary>
internal static class RunwaySteps
{
    public const string Submit = "submit";
    public const string Render = "render";
    public const string Errors = "errors";

    public static readonly string[] All = [Submit, Render, Errors];

    /// <summary>Steps that cost nothing: <c>readonly</c> selects only these.</summary>
    public static readonly string[] Free = [Errors];
}

/// <summary>
/// The configuration and shared state of one run of the Runway live suite. A video job costs real money and the adapter
/// has no cancel route, so a submitted job runs to completion and is billed: every scenario that submits one declares the
/// cost of a render, taken from <c>LARI_TEST_LIVE_RUNWAY_COST_USD</c> (no default, so those scenarios stay skipped until
/// the owner sets it on purpose, together with a cap that covers it). In the dry run every client is built over a fake
/// handler on a <c>.invalid</c> host and the download allowlist names only a <c>.invalid</c> output host.
/// </summary>
internal sealed class RunwayLiveRun
{
    public const string DryBaseUrl = "https://runway.invalid";
    public const string DryOutputHost = "runway-output.invalid";
    public const string BadKey = "invalid-key-not-real";
    public const string Prompt = "A plain white circle slowly moving to the right on a black background";

    private static readonly Lazy<RunwayLiveRun> SharedRun = new(() => Create(Environment.GetEnvironmentVariable));

    private RunwayLiveRun(LiveSuite suite, FakeHttpMessageHandler? fake)
    {
        Suite = suite;
        Fake = fake;
    }

    /// <summary>The run configured from the process environment, created once so the cost guard spans every scenario.</summary>
    public static RunwayLiveRun Shared => SharedRun.Value;

    public LiveSuite Suite { get; }

    /// <summary>The fake upstream of the dry run; null in a live run.</summary>
    public FakeHttpMessageHandler? Fake { get; }

    public static RunwayLiveRun Create(Func<string, string?> env)
    {
        var suite = LiveSuite.Create(
            "runway", env, RunwaySteps.All, RunwaySteps.Free,
            dryDefaults: new Dictionary<string, string> { ["COST_USD"] = "0.01", ["WAIT"] = "1" });
        return new RunwayLiveRun(suite, suite.DryRun ? CreateFake() : null);
    }

    /// <summary>The declared cost of one render, or null when the variable is missing or not a decimal number.</summary>
    public decimal? RenderCostUsd
        => decimal.TryParse(Suite.Variable("COST_USD"), NumberStyles.Number, CultureInfo.InvariantCulture, out var cost) && cost >= 0 ? cost : null;

    /// <summary>Starts a scenario that submits a render: skips the test unless the cost is declared and fits the cap.</summary>
    public static RunwayLiveRun BeginPaid(string step, params string[] extraRequired)
    {
        var run = Shared;
        LiveXunit.Begin(run.Suite, step, 0m, ["COST_USD", .. extraRequired]);
        var cost = run.RenderCostUsd;
        Assert.SkipUnless(cost is not null, "LARI_TEST_LIVE_RUNWAY_COST_USD must be a number of US dollars (the cost of one render).");
        LiveXunit.Begin(run.Suite, step, cost!.Value, ["COST_USD", .. extraRequired]);
        return run;
    }

    /// <summary>Starts a free scenario.</summary>
    public static RunwayLiveRun BeginFree(string step)
    {
        var run = Shared;
        LiveXunit.Begin(run.Suite, step, 0m);
        return run;
    }

    public RunwayOptions Options(string? apiKey = null) => new()
    {
        ApiKey = apiKey ?? Suite.ApiKey,
        BaseUrl = Suite.BaseUrl(RunwayOptions.DefaultBaseUrl, DryBaseUrl),
        Model = Suite.Variable("MODEL") ?? RunwayOptions.DefaultModel,
        // The adapter's own deadline per call; the scenario token (the time limit) is what normally ends a scenario first.
        TimeoutSeconds = (int)Math.Clamp(Suite.MaxDuration.TotalSeconds + 5, 5, 3600),
        PollIntervalSeconds = Suite.DryRun ? 1 : new RunwayOptions().PollIntervalSeconds,
        DownloadHostAllowlist = Suite.DryRun ? [DryOutputHost] : new RunwayOptions().DownloadHostAllowlist
    };

    public RunwayVideoGenerationClient CreateClient(string? apiKey = null)
        => new(Options(apiKey), new HttpClient(Suite.CreateHandler(() => Fake!)) { Timeout = TimeSpan.FromMinutes(5) });

    private static VideoGenerationRequest Request() => new(Prompt, [], DurationSeconds: 2);

    /// <summary>Submits one job with the shortest duration the adapter sends and reads its status once. Does not wait for the render.</summary>
    public async Task SubmitAndReadStatusAsync(LiveScenario s)
    {
        var client = CreateClient();
        var handle = await client.SubmitAsync(Request(), cancellationToken: s.Token);

        Assert.False(string.IsNullOrWhiteSpace(handle.ProviderRequestId), "Runway returned no task id.");
        Assert.Equal("runway", handle.ProviderName);
        var status = await client.GetStatusAsync(handle, s.Token);

        Assert.True(Enum.IsDefined(status.State), $"The status maps to an undefined state {status.State}.");
        s.Note($"task_id_length={handle.ProviderRequestId.Length}; state={status.State}; model={handle.ModelId}; api_version={Options().ApiVersion}; "
               + "job_not_cancelled=true (the adapter has no cancel route: the job runs on and is billed)");
    }

    /// <summary>Submits one job, polls its status until it ends, and downloads the video through the adapter's allowlisted, size-capped downloader.</summary>
    public async Task RenderAndDownloadAsync(LiveScenario s)
    {
        var client = CreateClient();
        var options = Options();
        var handle = await client.SubmitAsync(Request(), cancellationToken: s.Token);
        Assert.False(string.IsNullOrWhiteSpace(handle.ProviderRequestId), "Runway returned no task id.");

        GenerationJobStatus status = new(GenerationJobState.InProgress);
        var polls = 0;
        var maxPolls = Math.Max(1, new RunwayOptions().MaxPollAttempts);
        while (polls < maxPolls)
        {
            status = await client.GetStatusAsync(handle, s.Token);
            polls++;
            if (status.State != GenerationJobState.InProgress) break;
            await Task.Delay(Suite.DryRun ? TimeSpan.FromMilliseconds(5) : TimeSpan.FromSeconds(options.PollIntervalSeconds), s.Token);
        }

        Assert.True(status.State == GenerationJobState.Completed,
            $"The render did not complete: state {status.State} after {polls} polls (code {status.FailureCode ?? "none"}).");
        var result = await client.GetResultAsync(handle, s.Token);

        Assert.NotEmpty(result.Video.Content);
        Assert.StartsWith("video/", result.Video.ContentType, StringComparison.OrdinalIgnoreCase);
        s.Note($"polls={polls}; video_bytes={result.Video.Content.Length}; content_type={result.Video.ContentType}; duration={result.Video.DurationSeconds}s; api_version={options.ApiVersion}");
    }

    /// <summary>A bad key must be refused before any job is created, with a message that does not carry the key.</summary>
    public async Task RejectsABadKeyAsync(LiveScenario s)
    {
        var client = CreateClient(BadKey);
        var error = await Assert.ThrowsAnyAsync<Exception>(() => client.SubmitAsync(Request(), cancellationToken: s.Token));

        var http = Assert.IsType<HttpRequestException>(error);
        Assert.Contains("401", http.Message);
        Assert.DoesNotContain(BadKey, http.Message, StringComparison.Ordinal);
        s.Note("status=401; key_not_in_message=true");
    }

    /// <summary>A local stand-in for Runway: the adapter's own assumption of the wire shape (taken from its fake-handler tests), not a recording of the service.</summary>
    private static FakeHttpMessageHandler CreateFake()
    {
        var polls = new Dictionary<string, int>();
        var next = 0;
        return new FakeHttpMessageHandler(request =>
        {
            var host = request.RequestUri?.Host ?? string.Empty;
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (host == DryOutputHost) return HttpResponses.Bytes(Mp4(), "video/mp4");
            if (request.Headers.Authorization?.Parameter != LiveSuite.FakeKey)
                return HttpResponses.Json(HttpStatusCode.Unauthorized, """{"error":"Invalid API key"}""");
            if (!request.Headers.Contains("X-Runway-Version"))
                return HttpResponses.Json(HttpStatusCode.BadRequest, """{"error":"X-Runway-Version header is required"}""");
            if (request.Method == HttpMethod.Post && path == "/v1/text_to_video")
            {
                var id = $"dry-task-{Interlocked.Increment(ref next)}";
                lock (polls) polls[id] = 0;
                return HttpResponses.Json(HttpStatusCode.OK, $$"""{"id":"{{id}}"}""");
            }

            if (request.Method == HttpMethod.Get && path.StartsWith("/v1/tasks/", StringComparison.Ordinal))
            {
                var id = path["/v1/tasks/".Length..];
                int count;
                lock (polls) { polls.TryGetValue(id, out count); polls[id] = count + 1; }
                return count == 0
                    ? HttpResponses.Json(HttpStatusCode.OK, """{"status":"RUNNING"}""")
                    : HttpResponses.Json(HttpStatusCode.OK, $$"""{"status":"SUCCEEDED","output":["https://{{DryOutputHost}}/dry/video.mp4"]}""");
            }

            return HttpResponses.Json(HttpStatusCode.NotFound, """{"error":"Not Found"}""");
        });
    }

    private static byte[] Mp4()
        => [0x00, 0x00, 0x00, 0x18, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'m', (byte)'p', (byte)'4', (byte)'2', 0x00, 0x00, 0x00, 0x00, 0x6D, 0x70, 0x34, 0x32];
}

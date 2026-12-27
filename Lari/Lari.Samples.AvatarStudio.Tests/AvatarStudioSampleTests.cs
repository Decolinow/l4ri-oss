using Lari.AI.Core.Generation.Domain;
using Lari.Samples.AvatarStudio;
using Lari.Samples.Common;

namespace Lari.Samples.AvatarStudio.Tests;

internal static class Studio
{
    // The media objects are written through the storage layout (the tenant segment), so they sit in a sub-folder of the run directory.
    internal static bool StoredFileExists(string directory, string name) => Directory.EnumerateFiles(directory, name, SearchOption.AllDirectories).Any();

    public static string NewDirectory()
        => Path.Combine(Path.GetTempPath(), "lari-samples-tests", "avatar-studio", Guid.NewGuid().ToString("N"));

    public static Task NoWait(TimeSpan wait, CancellationToken cancellationToken) => Task.CompletedTask;

    public static async Task<(int Exit, string Output, StudioResult? Result)> RunAsync(
        string directory, CancellationToken cancellationToken, params string[] extraArgs)
    {
        var writer = new StringWriter();
        var (exit, result) = await AvatarStudioApp.RunWithResultAsync(
            ["--out", directory, .. extraArgs], writer, SampleMode.Offline,
            // The offline mode ignores keys: these would be read in real mode only.
            name => name == AvatarStudioApp.Variables.ElevenLabsKey ? "must-never-appear" : null,
            delay: NoWait, cancellationToken: cancellationToken);
        return (exit, writer.ToString(), result);
    }
}

/// <summary>Runs the default offline scenario once; the facts below assert parts of it.</summary>
public sealed class StudioRunFixture : IAsyncLifetime
{
    public string Directory { get; } = Studio.NewDirectory();

    public int Exit { get; private set; } = -1;

    public string Output { get; private set; } = string.Empty;

    public StudioResult Result { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        (Exit, Output, var result) = await Studio.RunAsync(Directory, CancellationToken.None);
        Result = result!;
    }

    public ValueTask DisposeAsync()
    {
        try
        {
            System.IO.Directory.Delete(Directory, recursive: true);
        }
        catch (IOException)
        {
        }

        return ValueTask.CompletedTask;
    }
}

public sealed class AvatarStudioSampleTests(StudioRunFixture run) : IClassFixture<StudioRunFixture>
{

    private StudioResult Result => run.Result;

    [Fact(Timeout = 120000)]
    public void The_offline_run_writes_the_speech_the_video_the_subtitle_and_prints_the_cost_table()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.Equal(0, run.Exit);
        Assert.Contains("Mode: offline", run.Output);
        foreach (var file in new[] { "speech.wav", "avatar.mp4", "avatar.srt" })
        {
            Assert.True(Studio.StoredFileExists(run.Directory, file), file);
        }

        Assert.Contains("operation         provider     units  unit cost  total", run.Output);
        Assert.Contains("speech.character  fake-speech  152    0.00002    0.00304 USD", run.Output);
        Assert.Contains("avatar.second     fake-avatar  2      0.05000    0.10000 USD", run.Output);
        Assert.Contains("total: 0.10304 USD (one ledger row per provider call)", run.Output);
    }

    [Fact(Timeout = 120000)]
    public void Voice_design_returns_previews_and_stores_nothing_until_a_pick()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.Contains("previews: preview-1, preview-2 (nothing is stored yet)", run.Output);
        Assert.Equal("0", Result.Notes["createCallsBeforePick"]);
        Assert.Equal("voice-preview-1", Result.Notes["voiceId"]);
        Assert.Equal(1, Result.Backend!.Design.DesignCalls);
        Assert.Equal(1, Result.Backend.Design.CreateCalls);
    }

    [Fact(Timeout = 120000)]
    public async Task A_different_pick_creates_the_voice_of_that_preview()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var directory = Studio.NewDirectory();
        var (exit, _, result) = await Studio.RunAsync(directory, TestContext.Current.CancellationToken, "--pick", "2");

        Assert.Equal(0, exit);
        Assert.Equal("voice-preview-2", result!.Notes["voiceId"]);
    }

    [Fact(Timeout = 120000)]
    public void Cloning_is_refused_without_a_record_makes_no_provider_call_and_is_allowed_with_one()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.Equal("no consent record was supplied", Result.Notes["refusal"]);
        Assert.Equal("0", Result.Notes["cloneCallsAfterRefusal"]);
        Assert.Equal("accepted", Result.Notes["consent"]);
        Assert.Equal(1, Result.Backend!.Cloning.CloneCalls);
        Assert.Equal("1", Result.Notes["profiles"]);
    }

    [Fact(Timeout = 120000)]
    public void A_request_with_two_visual_sources_is_rejected_by_the_validator_before_any_client_call()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var problem = TalkingAvatarGenerationRequestValidator.Validate(new TalkingAvatarGenerationRequest(
            Image: FakeMedia.TinyPng(), ImageContentType: "image/png", ImageUri: "https://example.test/p.png",
            Audio: FakeMedia.SilentWav(), AudioContentType: FakeMedia.WavContentType));

        Assert.Equal("Provide exactly one visual source: image bytes, image URI, video bytes, or video URI.", problem);
        Assert.Equal(problem, Result.Notes["twoSources"]);
        // The only submit calls of the run are the real attempt and its retry.
        Assert.Equal(2, Result.Backend!.Avatar.SubmitCalls);
    }

    [Fact(Timeout = 120000)]
    public void A_retry_with_the_same_attempt_id_reuses_the_idempotency_key_and_never_creates_a_second_job()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.Equal("True", Result.Notes["retrySameJob"]);
        Assert.Equal(["avatar:avatar-attempt-1", "avatar:avatar-attempt-1"], Result.Backend!.Avatar.IdempotencyKeys);
        Assert.Equal(1, Result.Backend.Avatar.JobCount);
    }

    [Fact(Timeout = 120000)]
    public void Provider_data_of_the_handle_is_saved_but_never_printed()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var handle = File.ReadAllText(Path.Combine(run.Directory, "handle.json"));
        Assert.Contains("provider.invalid", handle);
        Assert.DoesNotContain("provider.invalid", run.Output);
        Assert.DoesNotContain("statusUrl", run.Output);
        Assert.DoesNotContain("providerData", run.Output);
    }

    [Fact(Timeout = 120000)]
    public void The_cost_table_counts_each_provider_call_once()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.Equal(2, Result.Ledger.Count);
        Assert.Equal(2, Result.Cost.Count);
        Assert.Equal(0.10304m, Result.Cost.Sum(c => c.Total));
        Assert.Equal(Result.Cost.Select(c => c.Operation).Order(), Result.Ledger.Select(r => r.LineItem.Operation).Order());
        Assert.Equal(["avatar:avatar-attempt-1", "speech"], Result.Ledger.Select(r => r.IdempotencyKey).Order(StringComparer.Ordinal));
    }

    [Fact(Timeout = 120000)]
    public void The_offline_mode_ignores_keys_in_the_environment()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        Assert.DoesNotContain("must-never-appear", run.Output);
        Assert.Contains("speech: fake-media", run.Output);
    }
}

public sealed class AvatarStudioRestartTests
{
    [Fact(Timeout = 120000)]
    public async Task The_poll_loop_stops_at_the_cap_with_a_saved_handle_and_resume_finishes_with_a_new_client_instance()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var directory = Studio.NewDirectory();

        var (firstExit, firstOutput, first) = await Studio.RunAsync(directory, TestContext.Current.CancellationToken, "--max-polls", "2");

        Assert.Equal(AvatarStudioApp.ExitCapReached, firstExit);
        Assert.False(first!.Completed);
        Assert.Contains("stopped after 2 checks (the cap)", firstOutput);
        Assert.Contains("run again with --resume", firstOutput);
        Assert.True(File.Exists(Path.Combine(directory, "handle.json")));
        Assert.False(Studio.StoredFileExists(directory, "avatar.mp4"));

        var (secondExit, secondOutput, second) = await Studio.RunAsync(directory, TestContext.Current.CancellationToken, "--resume");

        Assert.Equal(0, secondExit);
        Assert.True(second!.Completed);
        Assert.True(Studio.StoredFileExists(directory, "avatar.mp4"));
        // A new backend and a new client instance, over the same provider-side state: it submits nothing and finds the same job.
        Assert.NotSame(first.Backend!.Avatar, second.Backend!.Avatar);
        Assert.Equal(0, second.Backend.Avatar.SubmitCalls);
        Assert.Equal(1, second.Backend.Avatar.JobCount);
        Assert.Contains("resuming from handle.json", secondOutput);
        Assert.Single(second.Ledger);
    }

    [Fact(Timeout = 120000)]
    public async Task The_polling_runner_waits_with_a_growing_delay_and_never_sleeps_when_the_delay_is_injected()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var waits = new List<TimeSpan>();
        var directory = Studio.NewDirectory();
        var client = new FileBackedAvatarClient(Path.Combine(directory, "jobs.json"), pendingStatusChecks: 4);
        var handle = await client.SubmitAsync(
            new TalkingAvatarGenerationRequest(Image: FakeMedia.TinyPng(), ImageContentType: "image/png", Audio: FakeMedia.SilentWav(), AudioContentType: FakeMedia.WavContentType),
            "k", TestContext.Current.CancellationToken);
        var runner = new PollingRunner((wait, _) =>
        {
            waits.Add(wait);
            return Task.CompletedTask;
        });

        var outcome = await runner.RunAsync(
            client, handle, new PollPolicy(TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(120), 10),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(outcome.Completed);
        Assert.Equal(5, outcome.Attempts);
        Assert.Equal([TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(120), TimeSpan.FromMilliseconds(120)], waits);
        Assert.Equal(waits, outcome.Waits);
    }

    [Fact(Timeout = 120000)]
    public async Task Two_offline_runs_print_the_same_lines()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var first = await Studio.RunAsync(Studio.NewDirectory(), TestContext.Current.CancellationToken);
        var second = await Studio.RunAsync(Studio.NewDirectory(), TestContext.Current.CancellationToken);

        Assert.Equal(first.Output, second.Output);
    }

    [Fact(Timeout = 120000)]
    public async Task A_second_offline_run_in_the_same_folder_prints_the_same_lines()
    {
        var directory = Studio.NewDirectory();
        var first = await Studio.RunAsync(directory, TestContext.Current.CancellationToken);
        var second = await Studio.RunAsync(directory, TestContext.Current.CancellationToken);

        Assert.Equal(0, second.Exit);
        Assert.Equal(first.Output, second.Output);
    }
}

public sealed class ConsentGateTests
{
    private static readonly DateOnly Today = new(2026, 1, 1);

    private static string Record(string json)
    {
        var directory = Studio.NewDirectory();
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "consent.json");
        File.WriteAllText(path, json);
        return path;
    }

    [Theory(Timeout = 120000)]
    [InlineData(null, "no consent record was supplied")]
    [InlineData("missing.json", "the consent record file does not exist")]
    public void A_missing_record_is_refused(string? path, string reason)
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var decision = ConsentGate.Evaluate(path, Today);

        Assert.False(decision.Allowed);
        Assert.Equal(reason, decision.Reason);
    }

    [Theory(Timeout = 120000)]
    [InlineData("not json", "the consent record is not valid JSON of the expected shape")]
    [InlineData("{\"speaker\":\"\",\"purpose\":\"p\",\"date\":\"2025-12-01\",\"scope\":[\"voice-cloning\"]}", "the consent record names no speaker")]
    [InlineData("{\"speaker\":\"s\",\"purpose\":\"\",\"date\":\"2025-12-01\",\"scope\":[\"voice-cloning\"]}", "the consent record states no purpose")]
    [InlineData("{\"speaker\":\"s\",\"purpose\":\"p\",\"date\":\"2025-12-01\",\"scope\":[\"newsletter\"]}", "the consent record does not cover 'voice-cloning'")]
    [InlineData("{\"speaker\":\"s\",\"purpose\":\"p\",\"date\":\"2026-02-01\",\"scope\":[\"voice-cloning\"]}", "the consent record is dated in the future")]
    [InlineData("{\"speaker\":\"s\",\"purpose\":\"p\",\"date\":\"2025-01-01\",\"scope\":[\"voice-cloning\"],\"expiresOn\":\"2025-06-01\"}", "the consent record has expired")]
    public void An_invalid_record_is_refused(string json, string reason)
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var decision = ConsentGate.Evaluate(Record(json), Today);

        Assert.False(decision.Allowed);
        Assert.Equal(reason, decision.Reason);
    }

    [Fact(Timeout = 120000)]
    public void The_example_record_in_the_data_folder_is_valid()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var decision = ConsentGate.Evaluate(Path.Combine(AppContext.BaseDirectory, "data", "consent-example.json"), Today);

        Assert.True(decision.Allowed);
        Assert.Equal("Example Speaker", decision.Record!.Speaker);
    }

    [Fact(Timeout = 120000)]
    public async Task A_refused_decision_never_calls_the_provider_and_an_allowed_one_does_once()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var cloning = new FakeVoiceCloningClient();
        var request = new VoiceCloningRequest("n", FakeMedia.SilentWav(), FakeMedia.WavContentType, "r.wav");
        var refused = ConsentGate.Evaluate(null, Today);
        var allowed = ConsentGate.Evaluate(Path.Combine(AppContext.BaseDirectory, "data", "consent-example.json"), Today);

        var none = await ConsentGate.CloneIfConsentedAsync(cloning, refused, request, TestContext.Current.CancellationToken);
        Assert.Null(none);
        Assert.Equal(0, cloning.CloneCalls);

        var cloned = await ConsentGate.CloneIfConsentedAsync(cloning, allowed, request, TestContext.Current.CancellationToken);
        Assert.NotNull(cloned);
        Assert.Equal(1, cloning.CloneCalls);
    }
}

public sealed class AvatarStudioRealModeTests
{
    [Fact(Timeout = 120000)]
    public async Task Real_mode_is_refused_without_the_cost_confirmation_and_starts_nothing()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var writer = new StringWriter();
        var exit = await AvatarStudioApp.RunAsync(
            ["--out", Studio.NewDirectory()], writer, SampleMode.Parse("real", null), _ => "must-never-appear",
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, exit);
        Assert.Contains("Set LARI_SAMPLE_CONFIRM_COST=1 to confirm the cost and run.", writer.ToString());
        Assert.DoesNotContain("Step 1", writer.ToString());
        Assert.DoesNotContain("must-never-appear", writer.ToString());
    }

    [Fact(Timeout = 120000)]
    public async Task Real_mode_with_the_confirmation_names_the_module_keys_it_needs()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var writer = new StringWriter();
        var exit = await AvatarStudioApp.RunAsync(
            ["--out", Studio.NewDirectory()], writer, SampleMode.Parse("real", "1"), _ => null,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, exit);
        Assert.Contains("ELEVENLABS_API_KEY", writer.ToString());
        Assert.Contains("HEYGEN_API_KEY", writer.ToString());
        Assert.Contains("Nothing was started.", writer.ToString());
    }

    [Fact(Timeout = 120000)]
    public void Real_mode_maps_the_variables_to_module_configuration_and_prints_the_data_notice_but_never_a_key()
    {
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        var writer = new StringWriter();
        var console = new SampleConsole([], writer);
        var options = new SampleOptions();
        string? Read(string name) => name switch
        {
            "ELEVENLABS_API_KEY" => "synthetic-key-a",
            "HEYGEN_API_KEY" => "synthetic-key-b",
            _ => null
        };

        var names = RealMode.Prepare(console, writer, SampleMode.Parse("real", "1"), Read, options);

        Assert.NotNull(names);
        Assert.Equal("elevenlabs-media", names!.Speech);
        Assert.Equal("heygen-media", names.Avatar);
        Assert.Equal(string.Empty, names.Cloning);
        Assert.Equal("synthetic-key-a", options.Configuration["Modules:elevenlabs-media:ApiKey"]);
        Assert.Equal("synthetic-key-b", options.Configuration["Modules:heygen-media:ApiKey"]);
        var text = writer.ToString();
        Assert.Contains("a talking-avatar render is billed by the provider", text);
        Assert.Contains("biometric-adjacent data", text);
        Assert.DoesNotContain("synthetic-key", text);
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Text;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Shared.Concurrency;

namespace Lari.Samples.Common.Tests;

public sealed class EmbeddingTests
{
    // The first 16 bytes of the SHA-256 of the UTF-8 text, as produced by an independent tool.
    [Theory]
    [InlineData("hello", "2cf24dba5fb0a30e26e83b2ac5b9e29e")]
    [InlineData("lari", "1104a8340830cdea7438337fb2cb3647")]
    [InlineData("refund policy", "e8d1609411be5f9ca9e80ce3c2fb3000")]
    public async Task The_moved_generator_pins_the_vectors_it_always_produced(string text, string firstSixteenHashBytes)
    {
        var expected = Convert.FromHexString(firstSixteenHashBytes).Select(b => b / 255f).ToArray();

        var vector = await FakeVectorEmbeddingSeed.VectorOfAsync(text);

        Assert.Equal(expected, vector);
    }

    [Fact]
    public async Task Identical_text_has_cosine_similarity_one()
    {
        var left = await FakeVectorEmbeddingSeed.VectorOfAsync("same");
        var right = await FakeVectorEmbeddingSeed.VectorOfAsync("same");

        Assert.Equal(1d, FakeVectorEmbeddingSeed.CosineSimilarity(left, right), 6);
    }
}

public sealed class GenerationFakesTests
{
    [Fact(Timeout = 120000)]
    public async Task Fake_async_client_reports_in_progress_for_the_configured_calls_then_completed()
    {
        var client = new FakeAsyncGenerationClient<string, string>(request => $"result:{request}", pendingStatusChecks: 3);
        var handle = await client.SubmitAsync("job", cancellationToken: TestContext.Current.CancellationToken);

        var states = new List<GenerationJobState>();
        for (var i = 0; i < 5; i++)
        {
            states.Add((await client.GetStatusAsync(handle, TestContext.Current.CancellationToken)).State);
        }

        Assert.Equal(
            [GenerationJobState.InProgress, GenerationJobState.InProgress, GenerationJobState.InProgress,
                GenerationJobState.Completed, GenerationJobState.Completed],
            states);
        Assert.Equal("result:job", await client.GetResultAsync(handle, TestContext.Current.CancellationToken));
    }

    [Fact(Timeout = 120000)]
    public async Task Fetching_a_result_before_completion_throws_and_a_repeated_idempotency_key_reuses_the_job()
    {
        var client = new FakeAsyncGenerationClient<string, string>(request => request, pendingStatusChecks: 1);
        var first = await client.SubmitAsync("a", "key-1", TestContext.Current.CancellationToken);
        var second = await client.SubmitAsync("a", "key-1", TestContext.Current.CancellationToken);

        Assert.Equal(first.ProviderRequestId, second.ProviderRequestId);
        Assert.Equal(1, client.SubmittedJobs);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.GetResultAsync(first, TestContext.Current.CancellationToken));
    }

    [Fact(Timeout = 120000)]
    public async Task A_failing_job_ends_failed_with_its_code()
    {
        var client = new FakeAsyncGenerationClient<string, string>(r => r, pendingStatusChecks: 0, failureCode: "boom");
        var handle = await client.SubmitAsync("a", cancellationToken: TestContext.Current.CancellationToken);

        var status = await client.GetStatusAsync(handle, TestContext.Current.CancellationToken);

        Assert.Equal(GenerationJobState.Failed, status.State);
        Assert.Equal("boom", status.FailureCode);
    }

    [Fact(Timeout = 120000)]
    public async Task Speech_returns_a_valid_wav_and_character_usage()
    {
        var client = new FakeSpeechSynthesisClient();

        var result = await client.SynthesizeAsync(new SpeechSynthesisRequest("Hello"), TestContext.Current.CancellationToken);

        Assert.Equal("RIFF", Encoding.ASCII.GetString(result.Content!, 0, 4));
        Assert.Equal("WAVE", Encoding.ASCII.GetString(result.Content!, 8, 4));
        Assert.Equal(5, result.Usage!.Characters);
        Assert.Single(client.Requests);
    }

    [Fact(Timeout = 120000)]
    public async Task Voice_design_creates_a_voice_only_for_the_chosen_preview()
    {
        var client = new FakeVoiceDesignClient();

        var design = await client.DesignAsync(new VoiceDesignRequest("warm"), TestContext.Current.CancellationToken);
        Assert.Equal(0, client.CreateCalls);
        var created = await client.CreateVoiceAsync(
            new VoiceCreationRequest("Narrator", "warm", design.Previews[1].GeneratedVoiceId),
            TestContext.Current.CancellationToken);

        Assert.Equal("voice-preview-2", created.ExternalVoiceId);
        Assert.Equal(1, client.CreateCalls);
    }

    [Fact(Timeout = 120000)]
    public async Task Voice_cloning_keeps_profiles_and_counts_calls()
    {
        var client = new FakeVoiceCloningClient();
        Assert.Equal(0, client.CloneCalls);

        var result = await client.CloneAsync(
            new VoiceCloningRequest("Mine", [1, 2, 3], "audio/wav", "ref.wav"), TestContext.Current.CancellationToken);

        Assert.Equal("cloned-voice-0001", result.VoiceProfileId);
        Assert.Single(await client.ListProfilesAsync(TestContext.Current.CancellationToken));
        Assert.Equal([1, 2, 3], (await client.GetReferenceAudioAsync(result.VoiceProfileId, TestContext.Current.CancellationToken)).Content);
    }

    [Fact(Timeout = 120000)]
    public async Task Talking_avatar_returns_a_video_with_captions_and_supports_the_job_pattern()
    {
        var client = new FakeTalkingAvatarClient(pendingStatusChecks: 1);
        var request = new TalkingAvatarGenerationRequest(
            Image: FakeMedia.TinyPng(), ImageContentType: "image/png", ScriptText: "Hi", VoiceProfileId: "v", GenerateCaptions: true);

        var direct = await client.GenerateAsync(request, TestContext.Current.CancellationToken);
        var handle = await client.SubmitAsync(request, cancellationToken: TestContext.Current.CancellationToken);
        var first = await client.GetStatusAsync(handle, TestContext.Current.CancellationToken);
        var second = await client.GetStatusAsync(handle, TestContext.Current.CancellationToken);

        Assert.Equal("ftyp", Encoding.ASCII.GetString(direct.Video.Content, 4, 4));
        Assert.NotNull(direct.Video.Subtitle);
        Assert.Equal(GenerationJobState.InProgress, first.State);
        Assert.Equal(GenerationJobState.Completed, second.State);
        Assert.Equal(direct.Video.Content, (await client.GetResultAsync(handle, TestContext.Current.CancellationToken)).Video.Content);
    }
}

public sealed class OcrTests
{
    [Fact(Timeout = 120000)]
    public async Task Registered_images_return_their_text_and_unknown_images_return_nothing()
    {
        var known = FakeMedia.TinyPng();
        var ocr = new FakeOcrService().Register(known, "Invoice 123");

        Assert.Equal("Invoice 123", await ocr.ExtractTextAsync(known, "image/png", TestContext.Current.CancellationToken));
        Assert.Equal(string.Empty, await ocr.ExtractTextAsync([9, 9, 9], null, TestContext.Current.CancellationToken));
        Assert.Equal(2, ocr.RequestedHashes.Count);
    }
}

public sealed class LockTests
{
    [Fact(Timeout = 120000)]
    public async Task A_second_owner_is_refused_until_release_and_a_lease_expires_on_the_clock()
    {
        var clock = new ManualTimeProvider();
        var locks = new InMemoryDistributedLockService(clock);

        var first = await locks.AcquireLockAsync("run-1", TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        var contender = await locks.AcquireLockAsync("run-1", TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.NotNull(first);
        Assert.Null(contender);

        clock.Advance(TimeSpan.FromSeconds(31));
        Assert.False(await first.RenewAsync(TestContext.Current.CancellationToken));
        var takeover = await locks.AcquireLockAsync("run-1", TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.NotNull(takeover);
        Assert.NotEqual(first.OwnerToken, takeover.OwnerToken);

        await takeover.ReleaseAsync(TestContext.Current.CancellationToken);
        Assert.NotNull(await locks.AcquireLockAsync("run-1", cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact(Timeout = 120000)]
    public async Task Renewal_extends_the_lease_and_other_resources_do_not_contend()
    {
        var clock = new ManualTimeProvider();
        var locks = new InMemoryDistributedLockService(clock);
        var handle = (await locks.AcquireLockAsync("a", TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken))!;

        clock.Advance(TimeSpan.FromSeconds(8));
        Assert.True(await handle.RenewAsync(TestContext.Current.CancellationToken));
        clock.Advance(TimeSpan.FromSeconds(8));

        Assert.Null(await locks.AcquireLockAsync("a", cancellationToken: TestContext.Current.CancellationToken));
        Assert.NotNull(await locks.AcquireLockAsync("b", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(handle.OwnerToken, locks.CurrentOwner("a"));
    }
}

public sealed class FakeSocialUpstreamTests
{
    [Fact(Timeout = 120000)]
    public async Task A_repeated_idempotency_key_replays_the_original_answer_and_counts_one_effect()
    {
        await using var upstream = await FakeSocialUpstream.StartAsync(TestContext.Current.CancellationToken);
        using var http = new HttpClient { BaseAddress = upstream.BaseAddress };

        var first = await PostXAsync(http, "hello", "key-1");
        var second = await PostXAsync(http, "hello", "key-1");
        var third = await PostXAsync(http, "hello", "key-2");

        Assert.Equal(first, second);
        Assert.NotEqual(first, third);
        Assert.Equal(2, upstream.EffectCount);
        Assert.Contains(upstream.Requests, request => request.Replayed);
        Assert.Equal(3, upstream.Requests.Count);
    }

    [Fact(Timeout = 120000)]
    public async Task The_https_form_serves_the_same_routes_to_a_client_that_trusts_only_its_own_certificate()
    {
        await using var upstream = await FakeSocialUpstream.StartHttpsAsync(TestContext.Current.CancellationToken);
        Assert.Equal("https", upstream.BaseAddress.Scheme);
        Assert.NotNull(upstream.Certificate);

        // A default client refuses the throwaway certificate.
        using var strict = new HttpClient { BaseAddress = upstream.BaseAddress };
        await Assert.ThrowsAsync<HttpRequestException>(() => PostXAsync(strict, "hello", "key-1"));

        using var trusting = new HttpClient(new SocketsHttpHandler
        {
            SslOptions = new System.Net.Security.SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, certificate, _, _) => upstream.IsTrustedCertificate(certificate)
            }
        })
        { BaseAddress = upstream.BaseAddress };
        var id = await PostXAsync(trusting, "hello", "key-1");

        Assert.False(string.IsNullOrEmpty(id));
        Assert.Equal(1, upstream.EffectCount);
    }

    [Fact(Timeout = 120000)]
    public async Task Idempotency_can_be_switched_off_to_show_the_duplicate_a_retry_causes()
    {
        await using var upstream = (await FakeSocialUpstream.StartAsync(TestContext.Current.CancellationToken))
            .HonourIdempotency(FakeSocialPlatform.X, false);
        using var http = new HttpClient { BaseAddress = upstream.BaseAddress };

        await PostXAsync(http, "hello", "key-1");
        await PostXAsync(http, "hello", "key-1");

        Assert.Equal(2, upstream.EffectCount);
    }

    [Fact(Timeout = 120000)]
    public async Task An_injected_429_carries_retry_after_and_has_no_effect()
    {
        await using var upstream = await FakeSocialUpstream.StartAsync(TestContext.Current.CancellationToken);
        upstream.InjectFailure(new FakeFailure(FakeSocialPlatform.X, FakeFailureKind.Status, 429, RetryAfterSeconds: 7));
        using var http = new HttpClient { BaseAddress = upstream.BaseAddress };

        using var rejected = await SendXAsync(http, "hello", "key-1");
        var retried = await PostXAsync(http, "hello", "key-1");

        Assert.Equal(HttpStatusCode.TooManyRequests, rejected.StatusCode);
        Assert.Equal("7", rejected.Headers.GetValues("Retry-After").Single());
        Assert.NotNull(retried);
        Assert.Equal(1, upstream.EffectCount);
    }

    [Fact(Timeout = 120000)]
    public async Task A_failure_after_the_effect_is_healed_by_the_replay_of_the_same_key()
    {
        await using var upstream = await FakeSocialUpstream.StartAsync(TestContext.Current.CancellationToken);
        upstream.InjectFailure(new FakeFailure(FakeSocialPlatform.X, FakeFailureKind.AfterEffect, 504));
        using var http = new HttpClient { BaseAddress = upstream.BaseAddress };

        using var lost = await SendXAsync(http, "hello", "key-1");
        var retried = await PostXAsync(http, "hello", "key-1");

        Assert.Equal(HttpStatusCode.GatewayTimeout, lost.StatusCode);
        Assert.Equal(upstream.Effects[0], retried);
        Assert.Equal(1, upstream.EffectCount);
    }

    [Fact(Timeout = 120000)]
    public async Task An_upload_failure_matches_the_video_put_only_and_leaves_the_created_item_in_place()
    {
        await using var upstream = await FakeSocialUpstream.StartAsync(TestContext.Current.CancellationToken);
        upstream.InjectFailure(new FakeFailure(FakeSocialPlatform.TikTok, FakeFailureKind.Status, 503, OnUpload: true));
        using var http = new HttpClient { BaseAddress = upstream.BaseAddress };

        var ct = TestContext.Current.CancellationToken;
        using var init = await http.PostAsync("/v2/post/publish/video/init/", JsonContent.Create(new { }), ct);
        var created = upstream.Effects.Single();
        using var failedPut = await http.PutAsync($"/upload/tiktok/{Uri.EscapeDataString(created)}", new ByteArrayContent([1]), ct);
        using var secondPut = await http.PutAsync($"/upload/tiktok/{Uri.EscapeDataString(created)}", new ByteArrayContent([1]), ct);

        Assert.Equal(HttpStatusCode.OK, init.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failedPut.StatusCode);
        Assert.True(secondPut.IsSuccessStatusCode);
        Assert.Equal(1, upstream.EffectCount);
    }

    [Fact(Timeout = 120000)]
    public async Task A_timeout_failure_holds_the_request_until_the_client_gives_up()
    {
        await using var upstream = await FakeSocialUpstream.StartAsync(TestContext.Current.CancellationToken);
        upstream.InjectFailure(new FakeFailure(FakeSocialPlatform.X, FakeFailureKind.Timeout));
        using var http = new HttpClient { BaseAddress = upstream.BaseAddress, Timeout = TimeSpan.FromMilliseconds(300) };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SendXAsync(http, "hello", "key-1"));

        Assert.Equal(0, upstream.EffectCount);
    }

    [Fact(Timeout = 120000)]
    public async Task Every_platform_creates_an_item_and_reports_its_status()
    {
        await using var upstream = await FakeSocialUpstream.StartAsync(TestContext.Current.CancellationToken);
        using var http = new HttpClient { BaseAddress = upstream.BaseAddress };

        var meta = await (await http.PostAsJsonAsync("/v27.0/12345/feed", new { message = "m" }, TestContext.Current.CancellationToken))
            .Content.ReadFromJsonAsync<Dictionary<string, string>>(TestContext.Current.CancellationToken);
        var metaStatus = await http.GetStringAsync($"/v27.0/{meta!["id"]}?fields=id,is_published", TestContext.Current.CancellationToken);

        using var linkedIn = await http.PostAsJsonAsync("/v2/ugcPosts", new { }, TestContext.Current.CancellationToken);
        var share = linkedIn.Headers.GetValues("x-restli-id").Single();
        var linkedInStatus = await http.GetStringAsync($"/v2/ugcPosts/{Uri.EscapeDataString(share)}", TestContext.Current.CancellationToken);

        using var init = await http.PostAsync("/upload/youtube/v3/videos?uploadType=resumable&part=snippet,status", JsonContent.Create(new { }), TestContext.Current.CancellationToken);
        using var put = await http.PutAsync(init.Headers.Location, new ByteArrayContent([1, 2, 3]), TestContext.Current.CancellationToken);
        var video = (await put.Content.ReadFromJsonAsync<Dictionary<string, string>>(TestContext.Current.CancellationToken))!["id"];
        var videoStatus = await http.GetStringAsync($"/youtube/v3/videos?part=status&id={video}", TestContext.Current.CancellationToken);

        using var tikTok = await http.PostAsJsonAsync("/v2/post/publish/video/init/", new { }, TestContext.Current.CancellationToken);
        var publishId = (await tikTok.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(TestContext.Current.CancellationToken))
            .GetProperty("data").GetProperty("publish_id").GetString();
        using var tikTokStatus = await http.PostAsJsonAsync("/v2/post/publish/status/fetch/", new { publish_id = publishId }, TestContext.Current.CancellationToken);

        Assert.Contains("\"is_published\":true", metaStatus);
        Assert.Contains("PUBLISHED", linkedInStatus);
        Assert.Equal(11, video.Length);
        Assert.Contains("processed", videoStatus);
        Assert.Contains("PUBLISH_COMPLETE", await tikTokStatus.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(4, upstream.EffectCount);
    }

    [Fact(Timeout = 120000)]
    public async Task The_recorded_requests_never_keep_the_credential()
    {
        await using var upstream = await FakeSocialUpstream.StartAsync(TestContext.Current.CancellationToken);
        using var http = new HttpClient { BaseAddress = upstream.BaseAddress };
        http.DefaultRequestHeaders.Authorization = new("Bearer", "sample-token-value");

        await PostXAsync(http, "hello", "key-1");

        Assert.DoesNotContain(upstream.Requests, request => request.Headers.Values.Any(v => v.Contains("sample-token-value")));
    }

    private static async Task<string> PostXAsync(HttpClient http, string text, string key)
    {
        using var response = await SendXAsync(http, text, key);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        return body.GetProperty("data").GetProperty("id").GetString()!;
    }

    private static async Task<HttpResponseMessage> SendXAsync(HttpClient http, string text, string key)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/2/tweets") { Content = JsonContent.Create(new { text }) };
        request.Headers.Add("X-Lari-Idempotency-Key", key);
        return await http.SendAsync(request);
    }
}

public sealed class SampleModeAndConsoleTests
{
    [Fact]
    public void Mode_defaults_to_offline_and_parses_real_with_confirmation()
    {
        Assert.False(SampleMode.Parse(null, null).IsReal);
        Assert.False(SampleMode.Parse("  ", "1").IsReal);
        var real = SampleMode.Parse("REAL", "true");
        Assert.True(real.IsReal);
        Assert.True(real.CostConfirmed);
        Assert.False(SampleMode.Parse("real", "0").CostConfirmed);
    }

    [Fact]
    public void An_unknown_mode_is_rejected_instead_of_silently_going_offline()
    {
        Assert.Throws<ArgumentException>(() => SampleMode.Parse("live", null));
    }

    [Fact]
    public void Environment_lookup_can_be_substituted()
    {
        var mode = SampleMode.FromEnvironment(name => name == SampleMode.ModeVariable ? "real" : null);

        Assert.True(mode.IsReal);
        Assert.False(mode.CostConfirmed);
    }

    [Fact]
    public void Real_mode_without_confirmation_prints_the_warning_and_refuses()
    {
        var output = new StringWriter();

        Assert.True(SampleMode.Offline.TryConfirmCost(output));
        Assert.Equal(string.Empty, output.ToString());
        Assert.False(new SampleMode(SampleRunMode.Real, false).TryConfirmCost(output));
        Assert.Contains("LARI_SAMPLE_CONFIRM_COST=1", output.ToString());
        Assert.True(new SampleMode(SampleRunMode.Real, true).TryConfirmCost(new StringWriter()));
    }

    [Fact]
    public void Console_prints_a_banner_steps_and_a_fixed_width_table()
    {
        var output = new StringWriter { NewLine = "\n" };
        var console = new SampleConsole([], output);

        console.Banner("Demo", SampleMode.Offline);
        console.Step("Ask");
        console.Table("rows", ["Name", "Qty"], [["apple", "3"], ["fig", "12"]]);

        Assert.Equal(
            "LARI sample: Demo\nMode: offline\n\n== Step 1: Ask\nName   Qty\n-----  ---\napple  3\nfig    12\n",
            output.ToString());
    }

    [Fact]
    public void Json_switch_replaces_text_with_one_object_in_key_order()
    {
        var output = new StringWriter { NewLine = "\n" };
        var console = new SampleConsole(["--json"], output);

        console.Line("hidden");
        console.Result("b", 2);
        console.Result("a", "x");
        console.WriteResults();

        Assert.True(console.Json);
        var text = output.ToString();
        Assert.DoesNotContain("hidden", text);
        Assert.True(text.IndexOf("\"a\"", StringComparison.Ordinal) < text.IndexOf("\"b\"", StringComparison.Ordinal));
    }

    [Fact]
    public void Manual_clock_and_ids_are_deterministic()
    {
        var clock = new ManualTimeProvider();
        var ids = new SequentialIdGenerator();

        clock.Advance(TimeSpan.FromMinutes(5));

        Assert.Equal(new DateTimeOffset(2026, 1, 1, 0, 5, 0, TimeSpan.Zero), clock.GetUtcNow());
        Assert.Equal("run-0001", ids.Next("run"));
        Assert.Equal("run-0002", ids.Next("run"));
        Assert.Equal("doc-0001", ids.Next("doc"));
        Assert.NotEqual(ids.NextGuid(), ids.NextGuid());
    }

    [Fact]
    public void Manual_timers_fire_only_when_the_clock_passes_their_due_time()
    {
        var clock = new ManualTimeProvider(manualTimers: true);
        var fired = 0;
        using var timer = clock.CreateTimer(_ => Interlocked.Increment(ref fired), null, TimeSpan.FromSeconds(10), Timeout.InfiniteTimeSpan);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5), clock);

        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.Equal(0, fired);
        Assert.False(cancellation.IsCancellationRequested);

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(cancellation.IsCancellationRequested);
        Assert.Equal(0, fired);

        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(1, fired);

        // A one-shot timer does not fire again.
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, fired);
    }

    [Fact]
    public void A_disposed_or_periodic_manual_timer_behaves_like_a_timer()
    {
        var clock = new ManualTimeProvider(manualTimers: true);
        var periodic = 0;
        var disposed = 0;
        using var every = clock.CreateTimer(_ => Interlocked.Increment(ref periodic), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        var gone = clock.CreateTimer(_ => Interlocked.Increment(ref disposed), null, TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
        gone.Dispose();

        clock.Advance(TimeSpan.FromSeconds(1));
        clock.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal(2, periodic);
        Assert.Equal(0, disposed);
    }

    [Fact]
    public void The_default_clock_keeps_wall_clock_timers()
    {
        var clock = new ManualTimeProvider();
        using var signal = new ManualResetEventSlim();
        using var timer = clock.CreateTimer(_ => signal.Set(), null, TimeSpan.FromMilliseconds(10), Timeout.InfiniteTimeSpan);

        Assert.True(signal.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
    }
}

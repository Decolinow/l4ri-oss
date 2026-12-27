using System.Net;
using System.Text;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.Google.Configuration;
using Lari.AI.Providers.Google.Media;
using Lari.AI.Testing.Http;
using Xunit;

namespace Lari.AI.Providers.Google.Tests;

public sealed class GoogleMediaGenerationClientTests
{
    [Fact]
    public async Task Imagen_posts_prompt_and_maps_inline_bytes()
    {
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"predictions":[{"bytesBase64Encoded":"aGVsbG8="}]}""",
                Encoding.UTF8,
                "application/json")
        });
        var client = new GoogleImagenGenerationClient(
            new GoogleMediaOptions { ProjectId = "project", Location = "us-central1", BaseUrl = "https://vertex.test", ImagenModel = "imagen-test", ImagenEditModel = "imagen-3.0-capability-001" },
            new HttpClient(handler),
            new FakeTokenProvider());

        var result = await client.GenerateAsync(
            new ImageGenerationRequest("red bicycle", [], "16:9", 1) { Quality = "high" },
            TestContext.Current.CancellationToken);

        Assert.Equal("google-imagen", result.ProviderName);
        Assert.Equal("hello"u8.ToArray(), result.Images[0].Content);
        Assert.Equal("Bearer", handler.Requests[^1].Header("Authorization")?.Split(' ')[0]);
        Assert.Equal("fake-token", handler.Requests[^1].Header("Authorization")?.Split(' ')[1]);
        Assert.Contains("sampleCount", handler.Requests[^1].Body);
        Assert.Contains("16:9", handler.Requests[^1].Body);
        Assert.DoesNotContain("quality", handler.Requests[^1].Body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Imagen_materializes_reference_images_for_conditioned_generation()
    {
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"predictions":[{"bytesBase64Encoded":"aGVsbG8="}]}""",
                Encoding.UTF8,
                "application/json")
        });
        var client = new GoogleImagenGenerationClient(
            new GoogleMediaOptions { ProjectId = "project", Location = "us-central1", BaseUrl = "https://vertex.test", ImagenModel = "imagen-test", ImagenEditModel = "imagen-3.0-capability-001" },
            new HttpClient(handler),
            new FakeTokenProvider());

        var result = await client.GenerateAsync(
            new ImageGenerationRequest(
                "brand character",
                [new ReferenceAsset("assets/tenant/reference.png", "image/png", Content: "input"u8.ToArray())]),
            TestContext.Current.CancellationToken);

        Assert.Equal("imagen-3.0-capability-001", result.ModelId);
        Assert.Contains("referenceImages", handler.Requests[^1].Body);
        Assert.Contains("aW5wdXQ=", handler.Requests[^1].Body);
    }

    [Fact]
    public async Task Imagen_edit_posts_raw_reference_image()
    {
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"predictions":[{"bytesBase64Encoded":"ZWRpdGVk"}]}""",
                Encoding.UTF8,
                "application/json")
        });
        var client = new GoogleImagenGenerationClient(
            new GoogleMediaOptions { ProjectId = "project", Location = "us-central1", BaseUrl = "https://vertex.test", ImagenModel = "imagen-test", ImagenEditModel = "imagen-3.0-capability-001" },
            new HttpClient(handler),
            new FakeTokenProvider());

        var result = await ((IImageEditingClient)client).EditAsync(
            new ImageEditRequest("make it blue", "source"u8.ToArray(), "image/png"),
            TestContext.Current.CancellationToken);

        Assert.Equal("edited"u8.ToArray(), result.Images[0].Content);
        Assert.Contains("REFERENCE_TYPE_RAW", handler.Requests[^1].Body);
        Assert.Contains("c291cmNl", handler.Requests[^1].Body);
    }

    [Fact]
    public async Task Veo_polls_long_running_operation_and_maps_inline_video()
    {
        var calls = 0;
        var handler = new FakeHttpMessageHandler(_ =>
        {
            calls++;
            return calls == 1
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"name":"projects/project/locations/us-central1/operations/op-1"}""", Encoding.UTF8, "application/json")
                }
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"done":true,"response":{"generatedSamples":[{"video":{"bytesBase64Encoded":"AAAAGGZ0eXAAAAAA"}}]}}""", Encoding.UTF8, "application/json")
                };
        });
        var client = new GoogleVeoGenerationClient(
            new GoogleMediaOptions
            {
                ImagenModel = "imagen-test",
                VideoModel = "veo-test",
                ProjectId = "project",
                Location = "us-central1",
                BaseUrl = "https://vertex.test",
                PollIntervalSeconds = 1,
                MaxPollAttempts = 2
            },
            new HttpClient(handler),
            new FakeTokenProvider());

        var result = await client.GenerateAsync(
            new VideoGenerationRequest("red bicycle moving", [], 4, "9:16"),
            TestContext.Current.CancellationToken);

        Assert.Equal("google-veo", result.ProviderName);
        Assert.Equal(Mp4, result.Video.Content);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Veo_sends_materialized_reference_images()
    {
        var calls = 0;
        var handler = new FakeHttpMessageHandler(_ =>
        {
            calls++;
            return calls == 1
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"name":"projects/project/locations/us-central1/operations/op-ref"}""", Encoding.UTF8, "application/json")
                }
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"done":true,"response":{"generatedSamples":[{"video":{"bytesBase64Encoded":"AAAAGGZ0eXAAAAAA"}}]}}""", Encoding.UTF8, "application/json")
                };
        });
        var client = new GoogleVeoGenerationClient(
            new GoogleMediaOptions
            {
                ImagenModel = "imagen-test",
                VideoModel = "veo-test",
                ProjectId = "project",
                Location = "us-central1",
                BaseUrl = "https://vertex.test",
                PollIntervalSeconds = 1,
                MaxPollAttempts = 2
            },
            new HttpClient(handler),
            new FakeTokenProvider());

        await client.GenerateAsync(
            new VideoGenerationRequest(
                "animate the character",
                [new ReferenceAsset("assets/tenant/reference.png", "image/png", Content: "input"u8.ToArray())],
                8),
            TestContext.Current.CancellationToken);

        Assert.Contains("referenceImages", handler.Requests[0].Body);
        Assert.Contains("aW5wdXQ=", handler.Requests[0].Body);
    }

    [Fact]
    public async Task Veo_sends_the_seed_the_negative_prompt_and_the_resolution_of_the_request()
    {
        var calls = 0;
        var handler = new FakeHttpMessageHandler(_ =>
        {
            calls++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    calls == 1
                        ? """{"name":"projects/project/locations/us-central1/operations/op-seed"}"""
                        : """{"done":true,"response":{"generatedSamples":[{"video":{"bytesBase64Encoded":"AAAAGGZ0eXAAAAAA"}}]}}""",
                    Encoding.UTF8,
                    "application/json")
            };
        });
        var client = new GoogleVeoGenerationClient(
            new GoogleMediaOptions
            {
                ImagenModel = "imagen-test", VideoModel = "veo-test", ProjectId = "project", Location = "us-central1",
                BaseUrl = "https://vertex.test", PollIntervalSeconds = 1, MaxPollAttempts = 2
            },
            new HttpClient(handler),
            new FakeTokenProvider());

        await client.GenerateAsync(
            new VideoGenerationRequest("a bicycle", [], 8, Resolution: "1080p") { Seed = 42, NegativePrompt = "blur" },
            TestContext.Current.CancellationToken);

        using var body = System.Text.Json.JsonDocument.Parse(handler.Requests[0].Body);
        var root = body.RootElement;
        Assert.Equal("blur", root.GetProperty("instances")[0].GetProperty("negativePrompt").GetString());
        Assert.Equal(42, root.GetProperty("parameters").GetProperty("seed").GetInt64());
        Assert.Equal("1080p", root.GetProperty("parameters").GetProperty("resolution").GetString());
    }

    [Fact]
    public async Task Veo_refuses_a_frame_rate_an_out_of_range_seed_and_an_unknown_resolution_before_any_request()
    {
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var client = new GoogleVeoGenerationClient(
            new GoogleMediaOptions { VideoModel = "veo-test", ProjectId = "project", Location = "us-central1", BaseUrl = "https://vertex.test" },
            new HttpClient(handler),
            new FakeTokenProvider());

        await Assert.ThrowsAsync<ArgumentException>(() => client.GenerateAsync(
            new VideoGenerationRequest("a bicycle", [], 8) { Fps = 30 }, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(() => client.GenerateAsync(
            new VideoGenerationRequest("a bicycle", [], 8) { Seed = -1 }, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(() => client.GenerateAsync(
            new VideoGenerationRequest("a bicycle", [], 8, Resolution: "8k"), TestContext.Current.CancellationToken));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Imagen_rejects_schema_drift_and_safety_block()
    {
        var invalidClient = new GoogleImagenGenerationClient(
            new GoogleMediaOptions { ProjectId = "project", Location = "us-central1", BaseUrl = "https://vertex.test", ImagenModel = "imagen-test", ImagenEditModel = "imagen-3.0-capability-001" },
            new HttpClient(new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"unexpected":true}""", Encoding.UTF8, "application/json")
            })),
            new FakeTokenProvider());
        await Assert.ThrowsAsync<InvalidDataException>(() => invalidClient.GenerateAsync(
            new ImageGenerationRequest("schema drift", []), TestContext.Current.CancellationToken));

        var safetyClient = new GoogleImagenGenerationClient(
            new GoogleMediaOptions { ProjectId = "project", Location = "us-central1", BaseUrl = "https://vertex.test", ImagenModel = "imagen-test", ImagenEditModel = "imagen-3.0-capability-001" },
            new HttpClient(new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("safety blocked", Encoding.UTF8, "text/plain")
            })),
            new FakeTokenProvider());
        var refused = await Assert.ThrowsAsync<LariException>(() => safetyClient.GenerateAsync(
            new ImageGenerationRequest("unsafe", []), TestContext.Current.CancellationToken));
        Assert.Equal(LariErrorCategory.InvalidRequest, refused.Category);
        Assert.Contains("safety blocked", refused.Message);
    }

    [Fact]
    public async Task Veo_polling_exhausted_is_a_lari_exception_with_model_unavailable()
    {
        var calls = 0;
        var client = new GoogleVeoGenerationClient(
            new GoogleMediaOptions
            {
                ImagenModel = "imagen-test",
                VideoModel = "veo-test",
                ProjectId = "project",
                Location = "us-central1",
                BaseUrl = "https://vertex.test",
                PollIntervalSeconds = 1,
                MaxPollAttempts = 1
            },
            new HttpClient(new FakeHttpMessageHandler(_ =>
            {
                calls++;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        calls == 1
                            ? """{"name":"projects/project/locations/us-central1/operations/op-timeout"}"""
                            : """{"done":false}""",
                        Encoding.UTF8,
                        "application/json")
                };
            })),
            new FakeTokenProvider());

        var error = await Assert.ThrowsAsync<LariException>(() => client.GenerateAsync(
            new VideoGenerationRequest("timeout", [], 4), TestContext.Current.CancellationToken));

        Assert.Equal(LariErrorCategory.ModelUnavailable, error.Category);
        Assert.Contains("polling deadline", error.Message);
    }

    [Fact]
    public async Task Veo_render_submitted_before_a_restart_is_fetched_by_handle()
    {
        const string operation = "projects/project/locations/us-central1/operations/op-restart";
        var handlerA = new FakeHttpMessageHandler(_ => HttpResponses.Json(HttpStatusCode.OK, $$"""{"name":"{{operation}}"}"""));
        var submitter = (IAsyncGenerationClient<VideoGenerationRequest, VideoGenerationResult>)new GoogleVeoGenerationClient(
            VeoOptions(), new HttpClient(handlerA), new FakeTokenProvider());

        var handle = await submitter.SubmitAsync(
            new VideoGenerationRequest("red bicycle moving", [], 4, "9:16"),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(operation, handle.ProviderRequestId);
        Assert.Equal("google-veo", handle.ProviderName);

        // A new client instance with its own handler stands for a restarted process.
        var handlerB = new FakeHttpMessageHandler(_ => HttpResponses.Json(
            HttpStatusCode.OK,
            """{"done":true,"response":{"generatedSamples":[{"video":{"bytesBase64Encoded":"AAAAGGZ0eXAAAAAA"}}]}}"""));
        var fetcher = (IAsyncGenerationClient<VideoGenerationRequest, VideoGenerationResult>)new GoogleVeoGenerationClient(
            VeoOptions(), new HttpClient(handlerB), new FakeTokenProvider());

        var status = await fetcher.GetStatusAsync(handle, TestContext.Current.CancellationToken);
        var result = await fetcher.GetResultAsync(handle, TestContext.Current.CancellationToken);

        Assert.Equal(GenerationJobState.Completed, status.State);
        Assert.Equal(Mp4, result.Video.Content);
        Assert.Equal(4, result.Video.DurationSeconds);
        Assert.DoesNotContain(handlerB.Requests, request => request.Uri!.AbsolutePath.EndsWith(":predictLongRunning", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Veo_status_maps_operation_error_to_failed()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Json(
            HttpStatusCode.OK, """{"done":true,"error":{"code":3,"message":"blocked by policy"}}"""));
        var client = (IAsyncGenerationClient<VideoGenerationRequest, VideoGenerationResult>)new GoogleVeoGenerationClient(
            VeoOptions(), new HttpClient(handler), new FakeTokenProvider());
        var handle = new GenerationJobHandle("projects/project/locations/us-central1/operations/op-2", "google-veo");

        var status = await client.GetStatusAsync(handle, TestContext.Current.CancellationToken);

        Assert.Equal(GenerationJobState.Failed, status.State);
        Assert.Contains("blocked by policy", status.FailureMessage);
        var notCompleted = await Assert.ThrowsAsync<LariException>(() => client.GetResultAsync(handle, TestContext.Current.CancellationToken));
        Assert.Equal(LariErrorCategory.InvalidRequest, notCompleted.Category);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, LariErrorCategory.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden, LariErrorCategory.Unauthorized)]
    [InlineData(HttpStatusCode.TooManyRequests, LariErrorCategory.RateLimited)]
    [InlineData(HttpStatusCode.ServiceUnavailable, LariErrorCategory.ModelUnavailable)]
    [InlineData(HttpStatusCode.BadRequest, LariErrorCategory.InvalidRequest)]
    [InlineData(HttpStatusCode.InternalServerError, LariErrorCategory.ProviderError)]
    public async Task Imagen_and_Veo_http_failures_are_lari_exceptions_with_a_category(HttpStatusCode status, LariErrorCategory category)
    {
        var token = TestContext.Current.CancellationToken;
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Json(status, """{"error":"nope"}"""));
        var imagenOptions = VeoOptions();
        imagenOptions.ImagenEditModel = "imagen-edit-test";
        var imagen = new GoogleImagenGenerationClient(imagenOptions, new HttpClient(handler), new FakeTokenProvider());
        var veo = new GoogleVeoGenerationClient(VeoOptions(), new HttpClient(handler), new FakeTokenProvider());

        var generate = await Assert.ThrowsAsync<LariException>(() => imagen.GenerateAsync(new ImageGenerationRequest("a cat", []), token));
        var edit = await Assert.ThrowsAsync<LariException>(() => imagen.EditAsync(new ImageEditRequest("a cat", [1, 2, 3], "image/png"), token));
        var submit = await Assert.ThrowsAsync<LariException>(() => veo.SubmitAsync(new VideoGenerationRequest("animate", [], 8), cancellationToken: token));
        var poll = await Assert.ThrowsAsync<LariException>(() => ((IAsyncGenerationClient<VideoGenerationRequest, VideoGenerationResult>)veo)
            .GetStatusAsync(new GenerationJobHandle("projects/project/locations/us-central1/operations/op", "google-veo"), token));

        Assert.All(new[] { generate, edit, submit, poll }, error =>
        {
            Assert.Equal(category, error.Category);
            Assert.Contains($"({(int)status})", error.Message);
        });
    }

    [Fact]
    public async Task Veo_operation_that_fails_while_polling_is_a_lari_provider_error()
    {
        var calls = 0;
        var handler = new FakeHttpMessageHandler(_ =>
        {
            calls++;
            return calls == 1
                ? HttpResponses.Json(HttpStatusCode.OK, """{"name":"projects/project/locations/us-central1/operations/op-f"}""")
                : HttpResponses.Json(HttpStatusCode.OK, """{"done":true,"error":{"code":3,"message":"blocked by policy"}}""");
        });
        var client = ValidatingClient(handler);

        var error = await Assert.ThrowsAsync<LariException>(() => client.GenerateAsync(
            new VideoGenerationRequest("animate", [], 4), TestContext.Current.CancellationToken));

        Assert.Equal(LariErrorCategory.ProviderError, error.Category);
        Assert.Contains("blocked by policy", error.Message);
    }

    // Publisher-model operations are read with fetchPredictOperation; a GET on the operation name does not exist.
    [Fact]
    public async Task Veo_reads_the_operation_through_fetchPredictOperation_of_its_model()
    {
        const string operation = "projects/project/locations/us-central1/publishers/google/models/veo-other/operations/op-7";
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Json(HttpStatusCode.OK, """{"done":false}"""));
        var client = (IAsyncGenerationClient<VideoGenerationRequest, VideoGenerationResult>)new GoogleVeoGenerationClient(
            VeoOptions(), new HttpClient(handler), new FakeTokenProvider());

        await client.GetStatusAsync(new GenerationJobHandle(operation, "google-veo"), TestContext.Current.CancellationToken);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("/v1/projects/project/locations/us-central1/publishers/google/models/veo-other:fetchPredictOperation", request.Uri!.AbsolutePath);
        using var body = System.Text.Json.JsonDocument.Parse(request.Body);
        Assert.Equal(operation, body.RootElement.GetProperty("operationName").GetString());
    }

    [Fact]
    public async Task Veo_failures_after_the_submit_name_the_paid_operation()
    {
        var late = VeoOperation([() => HttpResponses.Json(HttpStatusCode.OK, """{"done":false}""")]);
        var refused = VeoOperation([() => HttpResponses.Status(HttpStatusCode.NotFound)]);

        foreach (var handler in new[] { late, refused })
        {
            var error = await Assert.ThrowsAsync<LariException>(() => VeoClient(handler).GenerateAsync(
                new VideoGenerationRequest("animate", [], 4), TestContext.Current.CancellationToken));

            Assert.Contains("operations/op-x", error.Message);
        }
    }

    private static string VeoCompleted(string response)
        => "{\"done\":true,\"response\":" + response + "}";

    private static FakeHttpMessageHandler VeoOperation(Func<HttpResponseMessage>[] polls)
    {
        var calls = 0;
        return new FakeHttpMessageHandler(_ => calls++ == 0
            ? HttpResponses.Json(HttpStatusCode.OK, """{"name":"projects/project/locations/us-central1/operations/op-x"}""")
            : polls[Math.Min(calls - 2, polls.Length - 1)]());
    }

    [Fact]
    public async Task Veo_inline_video_above_the_cap_is_refused_as_too_large()
    {
        var handler = VeoOperation([() => HttpResponses.Json(HttpStatusCode.OK, VeoCompleted(
            "{\"generatedSamples\":[{\"video\":{\"bytesBase64Encoded\":\"" + new string('A', 4096) + "\"}}]}"))]);

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => VeoClient(handler, maxDownloadBytes: 1024).GenerateAsync(
            new VideoGenerationRequest("animate", [], 4), TestContext.Current.CancellationToken));

        Assert.Contains("exceeds the maximum download size", error.Message);
    }

    [Fact]
    public async Task Veo_inline_payload_that_is_not_an_mp4_is_refused()
    {
        var handler = VeoOperation([() => HttpResponses.Json(HttpStatusCode.OK, VeoCompleted(
            "{\"generatedSamples\":[{\"video\":{\"bytesBase64Encoded\":\"aGVsbG8gd29ybGQgaGVsbG8=\"}}]}"))]);

        await Assert.ThrowsAsync<InvalidDataException>(() => VeoClient(handler).GenerateAsync(
            new VideoGenerationRequest("animate", [], 4), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Veo_result_removed_by_the_content_filter_is_a_policy_refusal_not_a_format_error()
    {
        var handler = VeoOperation([() => HttpResponses.Json(HttpStatusCode.OK, VeoCompleted(
            "{\"raiMediaFilteredCount\":1,\"raiMediaFilteredReasons\":[\"unsafe prompt\"]}"))]);

        var error = await Assert.ThrowsAsync<LariException>(() => VeoClient(handler).GenerateAsync(
            new VideoGenerationRequest("animate", [], 4), TestContext.Current.CancellationToken));

        Assert.Equal(LariErrorCategory.ContentFiltered, error.Category);
        Assert.Contains("unsafe prompt", error.Message);
    }

    [Fact]
    public async Task Veo_polling_survives_a_transient_error_between_checks()
    {
        var handler = VeoOperation([
            () => HttpResponses.Json(HttpStatusCode.OK, "{\"done\":false}"),
            () => HttpResponses.Status(HttpStatusCode.ServiceUnavailable),
            () => HttpResponses.Json(HttpStatusCode.OK, VeoCompleted(
                "{\"generatedSamples\":[{\"video\":{\"bytesBase64Encoded\":\"AAAAGGZ0eXAAAAAA\"}}]}"))]);

        var options = VeoOptions();
        options.MaxPollAttempts = 6;
        var result = await new GoogleVeoGenerationClient(options, new HttpClient(handler), new FakeTokenProvider()).GenerateAsync(
            new VideoGenerationRequest("animate", [], 4), TestContext.Current.CancellationToken);

        Assert.Equal(Mp4, result.Video.Content);
        Assert.Equal(4, handler.Requests.Count);
    }

    [Fact]
    public async Task Veo_polling_gives_up_after_repeated_transient_errors_and_names_the_operation()
    {
        var handler = VeoOperation([() => HttpResponses.Status(HttpStatusCode.ServiceUnavailable)]);
        var client = new GoogleVeoGenerationClient(
            new GoogleMediaOptions
            {
                ImagenModel = "imagen-test", VideoModel = "veo-test", ProjectId = "project", Location = "us-central1",
                BaseUrl = "https://vertex.test", PollIntervalSeconds = 1, MaxPollAttempts = 20
            },
            new HttpClient(handler),
            new FakeTokenProvider());

        var error = await Assert.ThrowsAsync<LariException>(() => client.GenerateAsync(
            new VideoGenerationRequest("animate", [], 4), TestContext.Current.CancellationToken));

        Assert.Equal(LariErrorCategory.ModelUnavailable, error.Category);
        Assert.Contains("operations/op-x", error.Message);
    }

    [Fact]
    public async Task Imagen_result_removed_by_the_content_filter_is_a_policy_refusal_and_the_type_comes_from_the_bytes()
    {
        var filtered = new FakeHttpMessageHandler(_ => HttpResponses.Json(
            HttpStatusCode.OK, """{"predictions":[{"raiFilteredReason":"x"}],"raiMediaFilteredCount":1}"""));
        var typed = new FakeHttpMessageHandler(_ => HttpResponses.Json(
            HttpStatusCode.OK, "{\"predictions\":[{\"bytesBase64Encoded\":\"iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==\"}]}"));
        var options = new GoogleMediaOptions { ProjectId = "project", Location = "us-central1", BaseUrl = "https://vertex.test", ImagenModel = "imagen-test" };

        var error = await Assert.ThrowsAsync<LariException>(() => new GoogleImagenGenerationClient(options, new HttpClient(filtered), new FakeTokenProvider())
            .GenerateAsync(new ImageGenerationRequest("a cat", []), TestContext.Current.CancellationToken));
        var result = await new GoogleImagenGenerationClient(options, new HttpClient(typed), new FakeTokenProvider())
            .GenerateAsync(new ImageGenerationRequest("a cat", [], OutputFormat: "image/jpeg"), TestContext.Current.CancellationToken);

        Assert.Equal(LariErrorCategory.ContentFiltered, error.Category);
        Assert.Equal("image/png", result.Images[0].ContentType);
    }

    [Fact]
    public async Task Imagen_answer_above_the_cap_is_refused_while_it_is_read()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Json(HttpStatusCode.OK, new string(' ', 4096)));
        var options = new GoogleMediaOptions { ProjectId = "project", Location = "us-central1", BaseUrl = "https://vertex.test", ImagenModel = "imagen-test", MaxImageResponseBytes = 1024 };

        await Assert.ThrowsAsync<InvalidDataException>(() => new GoogleImagenGenerationClient(options, new HttpClient(handler), new FakeTokenProvider())
            .GenerateAsync(new ImageGenerationRequest("a cat", []), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Veo_resolution_defaults_to_720p()
    {
        var handler = VeoAcceptingHandler();
        var client = ValidatingClient(handler);

        await client.GenerateAsync(new VideoGenerationRequest("animate", [], 4), TestContext.Current.CancellationToken);

        Assert.Contains("\"resolution\":\"720p\"", handler.Requests[0].Body);
    }

    [Fact]
    public async Task Veo_resolution_is_taken_from_the_options()
    {
        var handler = VeoAcceptingHandler();
        var options = VeoOptions();
        options.VideoResolution = "1080p";
        var client = new GoogleVeoGenerationClient(options, new HttpClient(handler), new FakeTokenProvider());

        await client.GenerateAsync(new VideoGenerationRequest("animate", [], 4), TestContext.Current.CancellationToken);

        Assert.Contains("\"resolution\":\"1080p\"", handler.Requests[0].Body);
    }

    [Theory]
    [InlineData("1080p", "1080p")]
    [InlineData(" 4K ", "4k")]
    [InlineData("720P", "720p")]
    [InlineData("8k", "720p")]
    [InlineData("", "720p")]
    public void Veo_resolution_module_parameter_is_normalised_and_unknown_values_keep_the_default(string value, string expected)
    {
        var options = GoogleImagenGenerationClientFactory.BuildOptions(
            new Dictionary<string, string> { ["ProjectId"] = "project", ["VideoResolution"] = value });

        Assert.Equal(expected, options.VideoResolution);
    }

    [Fact]
    public void Veo_resolution_is_720p_when_the_parameter_is_absent()
        => Assert.Equal("720p", GoogleImagenGenerationClientFactory.BuildOptions(
            new Dictionary<string, string> { ["ProjectId"] = "project" }).VideoResolution);

    [Fact]
    public async Task Veo_status_of_a_running_operation_is_in_progress()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Json(HttpStatusCode.OK, """{"done":false}"""));
        var client = (IAsyncGenerationClient<VideoGenerationRequest, VideoGenerationResult>)new GoogleVeoGenerationClient(
            VeoOptions(), new HttpClient(handler), new FakeTokenProvider());

        var status = await client.GetStatusAsync(
            new GenerationJobHandle("projects/project/locations/us-central1/operations/op-3", "google-veo"),
            TestContext.Current.CancellationToken);

        Assert.Equal(GenerationJobState.InProgress, status.State);
    }

    private static readonly byte[] Mp4 = [0, 0, 0, 24, (byte)'f', (byte)'t', (byte)'y', (byte)'p', 0, 0, 0, 0];

    private static GoogleMediaOptions VeoOptions() => new()
    {
        ImagenModel = "imagen-test",
        VideoModel = "veo-test",
        ProjectId = "project",
        Location = "us-central1",
        BaseUrl = "https://vertex.test",
        PollIntervalSeconds = 1,
        MaxPollAttempts = 2
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Imagen_runs_the_model_of_the_request(bool withReference)
    {
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"predictions":[{"bytesBase64Encoded":"aGVsbG8="}]}""", Encoding.UTF8, "application/json")
        });
        var client = new GoogleImagenGenerationClient(
            new GoogleMediaOptions { ProjectId = "project", BaseUrl = "https://vertex.test", ImagenModel = "configured", ImagenEditModel = "configured-edit" },
            new HttpClient(handler),
            new FakeTokenProvider());
        ReferenceAsset[] references = withReference ? [new ReferenceAsset("ref", "image/png", Content: [1, 2, 3])] : [];

        var result = await client.GenerateAsync(
            new ImageGenerationRequest("scene", references) { ModelId = "imagen-other" }, TestContext.Current.CancellationToken);

        Assert.EndsWith("/models/imagen-other:predict", handler.Requests[^1].Uri!.AbsolutePath);
        Assert.Equal("imagen-other", result.ModelId);
    }

    private sealed class FakeTokenProvider : IGoogleAccessTokenProvider
    {
        public Task<string> GetAccessTokenAsync(CancellationToken cancellationToken = default)
            => Task.FromResult("fake-token");
    }
    private const string GcsCompletedPayload =
        """{"done":true,"response":{"videos":[{"gcsUri":"gs://output-bucket/renders/video.mp4","mimeType":"video/mp4"}]}}""";

    private static FakeHttpMessageHandler VeoWithDownload(Func<HttpResponseMessage> download)
    {
        var calls = 0;
        return new FakeHttpMessageHandler(_ =>
        {
            calls++;
            return calls switch
            {
                1 => HttpResponses.Json(HttpStatusCode.OK, """{"name":"projects/project/locations/us-central1/operations/op-gcs"}"""),
                2 => HttpResponses.Json(HttpStatusCode.OK, GcsCompletedPayload),
                _ => download()
            };
        });
    }

    private static GoogleVeoGenerationClient VeoClient(FakeHttpMessageHandler handler, long? maxDownloadBytes = null)
    {
        var options = VeoOptions();
        if (maxDownloadBytes is { } cap)
        {
            options.MaxDownloadBytes = cap;
        }

        return new GoogleVeoGenerationClient(options, new HttpClient(handler), new FakeTokenProvider());
    }

    private sealed class ThrowingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new InvalidOperationException("The body must not be read.");
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Veo_downloads_the_storage_object_as_bytes()
    {
        var handler = VeoWithDownload(() => HttpResponses.Bytes(Mp4, "video/mp4"));
        var client = VeoClient(handler);

        var result = await client.GenerateAsync(
            new VideoGenerationRequest("red bicycle moving", [], 4, "9:16"), TestContext.Current.CancellationToken);

        Assert.Equal(Mp4, result.Video.Content);
        Assert.Equal("storage.googleapis.com", handler.Requests[2].Uri!.Host);
        Assert.Equal("Bearer fake-token", handler.Requests[2].Header("Authorization"));
    }

    [Fact]
    public async Task Veo_download_larger_than_the_cap_is_refused()
    {
        var handler = VeoWithDownload(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new MemoryStream(new byte[64]))
        });
        var client = VeoClient(handler, maxDownloadBytes: 16);

        var exception = await Assert.ThrowsAsync<InvalidDataException>(() => client.GenerateAsync(
            new VideoGenerationRequest("red bicycle moving", [], 4, "9:16"), TestContext.Current.CancellationToken));

        Assert.Contains("maximum download size", exception.Message);
    }

    [Fact]
    public async Task Veo_download_with_a_declared_length_over_the_cap_is_refused_before_reading()
    {
        var handler = VeoWithDownload(() =>
        {
            var content = new StreamContent(new ThrowingStream());
            content.Headers.ContentLength = 64;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });
        var client = VeoClient(handler, maxDownloadBytes: 16);

        var exception = await Assert.ThrowsAsync<InvalidDataException>(() => client.GenerateAsync(
            new VideoGenerationRequest("red bicycle moving", [], 4, "9:16"), TestContext.Current.CancellationToken));

        Assert.Contains("maximum download size", exception.Message);
    }

    [Fact]
    public void The_default_download_cap_applies_when_the_module_does_not_set_one()
    {
        var options = GoogleImagenGenerationClientFactory.BuildOptions(
            new Dictionary<string, string> { ["ProjectId"] = "project" });

        Assert.Equal(GoogleMediaOptions.DefaultMaxDownloadBytes, options.MaxDownloadBytes);

        var overridden = GoogleImagenGenerationClientFactory.BuildOptions(
            new Dictionary<string, string> { ["ProjectId"] = "project", ["MaxDownloadBytes"] = "1024" });
        Assert.Equal(1024, overridden.MaxDownloadBytes);
    }
    private static ReferenceAsset Reference(int index)
        => new($"assets/tenant/reference-{index}.png", "image/png", Content: [1, 2, 3]);

    private static GoogleVeoGenerationClient ValidatingClient(FakeHttpMessageHandler handler)
        => new(VeoOptions(), new HttpClient(handler), new FakeTokenProvider());

    private static FakeHttpMessageHandler VeoAcceptingHandler()
    {
        var calls = 0;
        return new FakeHttpMessageHandler(_ =>
        {
            calls++;
            return calls == 1
                ? HttpResponses.Json(HttpStatusCode.OK, """{"name":"projects/project/locations/us-central1/operations/op-v"}""")
                : HttpResponses.Json(HttpStatusCode.OK, """{"done":true,"response":{"generatedSamples":[{"video":{"bytesBase64Encoded":"AAAAGGZ0eXAAAAAA"}}]}}""");
        });
    }

    [Fact]
    public async Task Veo_with_more_than_three_references_throws_before_any_request()
    {
        var handler = VeoAcceptingHandler();
        var client = ValidatingClient(handler);
        var references = Enumerable.Range(0, 4).Select(Reference).ToArray();

        await Assert.ThrowsAsync<ArgumentException>(() => client.GenerateAsync(
            new VideoGenerationRequest("animate", references, 8), TestContext.Current.CancellationToken));

        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(6)]
    public async Task Veo_with_references_and_a_duration_other_than_eight_throws(int duration)
    {
        var handler = VeoAcceptingHandler();
        var client = ValidatingClient(handler);

        await Assert.ThrowsAsync<ArgumentException>(() => client.GenerateAsync(
            new VideoGenerationRequest("animate", [Reference(0)], duration), TestContext.Current.CancellationToken));

        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(10)]
    [InlineData(0)]
    public async Task Veo_with_an_unsupported_duration_throws(int duration)
    {
        var handler = VeoAcceptingHandler();
        var client = ValidatingClient(handler);

        await Assert.ThrowsAsync<ArgumentException>(() => client.GenerateAsync(
            new VideoGenerationRequest("animate", [], duration), TestContext.Current.CancellationToken));

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Veo_with_an_unsupported_ratio_throws()
    {
        var handler = VeoAcceptingHandler();
        var client = ValidatingClient(handler);

        var exception = await Assert.ThrowsAsync<ArgumentException>(() => client.GenerateAsync(
            new VideoGenerationRequest("animate", [], 4, "1:1"), TestContext.Current.CancellationToken));

        Assert.Contains("16:9", exception.Message);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Veo_submit_applies_the_same_validation()
    {
        var handler = VeoAcceptingHandler();
        var submitter = (IAsyncGenerationClient<VideoGenerationRequest, VideoGenerationResult>)ValidatingClient(handler);

        await Assert.ThrowsAsync<ArgumentException>(() => submitter.SubmitAsync(
            new VideoGenerationRequest("animate", [], 5), cancellationToken: TestContext.Current.CancellationToken));

        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task Veo_without_a_ratio_uses_landscape(string? ratio)
    {
        var handler = VeoAcceptingHandler();
        var client = ValidatingClient(handler);

        await client.GenerateAsync(new VideoGenerationRequest("animate", [], 4, ratio), TestContext.Current.CancellationToken);

        Assert.Contains("\"aspectRatio\":\"16:9\"", handler.Requests[0].Body);
    }

    [Fact]
    public async Task Veo_with_three_references_and_eight_seconds_is_accepted()
    {
        var handler = VeoAcceptingHandler();
        var client = ValidatingClient(handler);
        var references = Enumerable.Range(0, 3).Select(Reference).ToArray();

        await client.GenerateAsync(new VideoGenerationRequest("animate", references, 8, "9:16"), TestContext.Current.CancellationToken);

        Assert.Contains("\"durationSeconds\":8", handler.Requests[0].Body);
    }

    [Fact]
    public void Model_ids_have_no_defaults_so_nothing_points_to_an_unconfirmed_model()
    {
        var options = new GoogleMediaOptions();
        Assert.Equal(string.Empty, options.ImagenModel);
        Assert.Equal(string.Empty, options.ImagenEditModel);
        Assert.Equal(string.Empty, options.VideoModel);

        var fromModule = GoogleImagenGenerationClientFactory.BuildOptions(
            new Dictionary<string, string> { ["ProjectId"] = "project" });
        Assert.Equal(string.Empty, fromModule.ImagenModel);
        Assert.Equal(string.Empty, fromModule.ImagenEditModel);
        Assert.Equal(string.Empty, fromModule.VideoModel);

        var explicitIds = GoogleImagenGenerationClientFactory.BuildOptions(new Dictionary<string, string>
        {
            ["ProjectId"] = "project",
            ["ImagenModel"] = "model-a",
            ["ImagenEditModel"] = "model-b",
            ["VideoModel"] = "model-c-preview"
        });
        Assert.Equal("model-a", explicitIds.ImagenModel);
        Assert.Equal("model-b", explicitIds.ImagenEditModel);
        Assert.Equal("model-c-preview", explicitIds.VideoModel);
    }

    [Fact]
    public async Task Calls_without_a_configured_model_fail_with_a_stable_code_before_any_request()
    {
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var unset = new GoogleMediaOptions { ProjectId = "project", BaseUrl = "https://vertex.test" };
        var imagen = new GoogleImagenGenerationClient(unset, new HttpClient(handler), new FakeTokenProvider());
        var veo = new GoogleVeoGenerationClient(unset, new HttpClient(handler), new FakeTokenProvider());
        var token = TestContext.Current.CancellationToken;

        var generate = await Assert.ThrowsAsync<GoogleMediaConfigurationException>(
            () => imagen.GenerateAsync(new ImageGenerationRequest("a cat", []), token));
        var withReference = await Assert.ThrowsAsync<GoogleMediaConfigurationException>(
            () => imagen.GenerateAsync(new ImageGenerationRequest("a cat", [Reference(1)]), token));
        var edit = await Assert.ThrowsAsync<GoogleMediaConfigurationException>(
            () => imagen.EditAsync(new ImageEditRequest("a cat", [1, 2, 3], "image/png"), token));
        var video = await Assert.ThrowsAsync<GoogleMediaConfigurationException>(
            () => veo.GenerateAsync(new VideoGenerationRequest("animate", [], 8), cancellationToken: token));
        var submit = await Assert.ThrowsAsync<GoogleMediaConfigurationException>(
            () => veo.SubmitAsync(new VideoGenerationRequest("animate", [], 8), cancellationToken: token));

        Assert.All(
            new[] { generate, withReference, edit, video, submit },
            error => Assert.Equal(GoogleMediaErrorCodes.ModelNotConfigured, error.Code));
        Assert.Equal("ImagenModel", generate.ParameterName);
        Assert.Equal("ImagenEditModel", withReference.ParameterName);
        Assert.Equal("ImagenEditModel", edit.ParameterName);
        Assert.Equal("VideoModel", video.ParameterName);
        Assert.Equal("VideoModel", submit.ParameterName);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task An_explicitly_configured_preview_model_is_used_as_given()
    {
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"predictions":[{"bytesBase64Encoded":"aGVsbG8="}]}""", Encoding.UTF8, "application/json")
        });
        var client = new GoogleImagenGenerationClient(
            new GoogleMediaOptions
            {
                ProjectId = "project",
                BaseUrl = "https://vertex.test",
                ImagenModel = "imagen-next-preview"
            },
            new HttpClient(handler),
            new FakeTokenProvider());

        var result = await client.GenerateAsync(new ImageGenerationRequest("a cat", []), TestContext.Current.CancellationToken);

        Assert.Equal("imagen-next-preview", result.ModelId);
        Assert.Contains("/models/imagen-next-preview:predict", handler.Requests[0].Uri!.ToString());
    }
}

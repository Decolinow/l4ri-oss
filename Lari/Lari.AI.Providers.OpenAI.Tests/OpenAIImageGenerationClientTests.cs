using System.Net;
using System.Text;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Providers.OpenAI.Configuration;
using Lari.AI.Providers.OpenAI.Image;
using Xunit;

namespace Lari.AI.Providers.OpenAI.Tests;

public sealed class OpenAIImageGenerationClientTests
{
    [Fact]
    public async Task GenerateAsync_maps_reported_token_usage_and_leaves_it_null_when_absent()
    {
        var withUsage = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"data":[{"b64_json":"aGVsbG8="}],"usage":{"input_tokens":12,"output_tokens":4096,"total_tokens":4108}}""",
                Encoding.UTF8,
                "application/json")
        });
        var withoutUsage = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"data":[{"b64_json":"aGVsbG8="}]}""", Encoding.UTF8, "application/json")
        });
        var options = new OpenAIOptions { ApiKey = "secret", BaseUrl = "https://api.example.test/v1" };
        var request = new ImageGenerationRequest("red bicycle", []);

        var first = await new OpenAIImageGenerationClient(options, new HttpClient(withUsage))
            .GenerateAsync(request, TestContext.Current.CancellationToken);
        var second = await new OpenAIImageGenerationClient(options, new HttpClient(withoutUsage))
            .GenerateAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(new GenerationUsage(12, 4096, 4108), first.Images[0].Usage);
        Assert.Null(second.Images[0].Usage);
    }

    [Fact]
    public async Task GenerateAsync_types_the_image_from_its_bytes_when_the_answer_names_no_format()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"data":[{"b64_json":"/9j/4AAQSkZJRgAB"}]}""", Encoding.UTF8, "application/json")
        });
        var client = new OpenAIImageGenerationClient(
            new OpenAIOptions { ApiKey = "secret", BaseUrl = "https://api.example.test/v1" },
            new HttpClient(handler));

        var result = await client.GenerateAsync(new ImageGenerationRequest("red bicycle", []), TestContext.Current.CancellationToken);

        Assert.Equal("image/jpeg", result.Images[0].ContentType);
    }

    [Fact]
    public async Task GenerateAsync_posts_prompt_and_maps_base64_image()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"data":[{"b64_json":"aGVsbG8=","revised_prompt":"revised","output_format":"png"}]}""",
                Encoding.UTF8,
                "application/json")
        });
        var client = new OpenAIImageGenerationClient(
            new OpenAIOptions { ApiKey = "secret", BaseUrl = "https://api.example.test/v1" },
            new HttpClient(handler));

        var result = await client.GenerateAsync(
            new ImageGenerationRequest("red bicycle", [], "1:1", 1),
            TestContext.Current.CancellationToken);

        Assert.Equal("openai", result.ProviderName);
        Assert.Equal("gpt-image-2.6-flare", result.ModelId);
        Assert.Single(result.Images);
        Assert.Equal("image/png", result.Images[0].ContentType);
        Assert.Equal("hello"u8.ToArray(), result.Images[0].Content);
        Assert.Equal(HttpMethod.Post, handler.Method);
        Assert.Equal("Bearer", handler.AuthorizationScheme);
        Assert.Equal("secret", handler.AuthorizationParameter);
        Assert.Contains("\"prompt\":\"red bicycle\"", handler.Body);
        Assert.Contains("\"size\":\"1024x1024\"", handler.Body);
    }

    [Fact]
    public async Task GenerateAsync_surfaces_provider_error_without_response_body()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent("""{"error":{"message":"rate limit"}}""", Encoding.UTF8, "application/json")
        });
        var client = new OpenAIImageGenerationClient(
            new OpenAIOptions { ApiKey = "secret", BaseUrl = "https://api.example.test/v1" },
            new HttpClient(handler));

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.GenerateAsync(
                new ImageGenerationRequest("red bicycle", []),
                TestContext.Current.CancellationToken));

        Assert.Contains("rate limit", exception.Message);
    }

    [Fact]
    public async Task GenerateAsync_rejects_unmaterialized_references()
    {
        var client = new OpenAIImageGenerationClient(
            new OpenAIOptions { ApiKey = "secret" },
            new HttpClient(new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK))));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            client.GenerateAsync(
                new ImageGenerationRequest(
                "brand character",
                [new ReferenceAsset("assets/tenant/reference.png", "image/png")]),
                TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task GenerateAsync_posts_materialized_reference_to_edit_endpoint()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"data":[{"b64_json":"cmVzdWx0","output_format":"png"}]}""",
                Encoding.UTF8,
                "application/json")
        });
        var client = new OpenAIImageGenerationClient(
            new OpenAIOptions { ApiKey = "secret", BaseUrl = "https://api.example.test/v1" },
            new HttpClient(handler));

        var result = await client.GenerateAsync(
            new ImageGenerationRequest(
                "brand character",
                [new ReferenceAsset("assets/tenant/reference.png", "image/png", Content: "input"u8.ToArray())],
                "1:1",
                1),
            TestContext.Current.CancellationToken);

        Assert.Equal("result"u8.ToArray(), result.Images[0].Content);
        Assert.Contains("name=\"image[]\"", handler.Body);
        Assert.Contains("brand character", handler.Body);
    }

    [Fact]
    public async Task EditAsync_posts_multipart_input_and_maps_edited_image()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"data":[{"b64_json":"ZWRpdGVk","output_format":"png"}]}""",
                Encoding.UTF8,
                "application/json")
        });
        var client = new OpenAIImageGenerationClient(
            new OpenAIOptions { ApiKey = "secret", BaseUrl = "https://api.example.test/v1" },
            new HttpClient(handler));

        var result = await ((IImageEditingClient)client).EditAsync(
            new ImageEditRequest("make it blue", "source"u8.ToArray(), "image/png"),
            TestContext.Current.CancellationToken);

        Assert.Equal("edited"u8.ToArray(), result.Images[0].Content);
        Assert.Contains("name=image", handler.Body);
        Assert.Contains("make it blue", handler.Body);
    }

    [Fact]
    public async Task GenerateAsync_rejects_invalid_schema()
    {
        var client = new OpenAIImageGenerationClient(
            new OpenAIOptions { ApiKey = "secret", BaseUrl = "https://api.example.test/v1" },
            new HttpClient(new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"unexpected":true}""", Encoding.UTF8, "application/json")
            })));

        await Assert.ThrowsAsync<InvalidDataException>(() => client.GenerateAsync(
            new ImageGenerationRequest("schema drift", []), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task GenerateAsync_surfaces_safety_block_and_timeout()
    {
        var safetyClient = new OpenAIImageGenerationClient(
            new OpenAIOptions { ApiKey = "secret", BaseUrl = "https://api.example.test/v1" },
            new HttpClient(new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("""{"error":{"message":"safety block"}}""", Encoding.UTF8, "application/json")
            })));
        var safety = await Assert.ThrowsAsync<HttpRequestException>(() => safetyClient.GenerateAsync(
            new ImageGenerationRequest("unsafe", []), TestContext.Current.CancellationToken));
        Assert.Contains("safety block", safety.Message);

        var timeoutClient = new OpenAIImageGenerationClient(
            new OpenAIOptions { ApiKey = "secret", BaseUrl = "https://api.example.test/v1" },
            new HttpClient(new RecordingHandler(_ => throw new TimeoutException("fixture timeout"))));
        await Assert.ThrowsAsync<TimeoutException>(() => timeoutClient.GenerateAsync(
            new ImageGenerationRequest("timeout", []), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task EditAsync_sends_the_mask_as_a_png_file_part()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"data":[{"b64_json":"aGVsbG8="}]}""", Encoding.UTF8, "application/json")
        });
        var client = new OpenAIImageGenerationClient(
            new OpenAIOptions { ApiKey = "secret", BaseUrl = "https://api.example.test/v1" },
            new HttpClient(handler));

        await ((IImageEditingClient)client).EditAsync(
            new ImageEditRequest("edit", [1, 2, 3], "image/png", Mask: Convert.ToBase64String([9, 8, 7])),
            TestContext.Current.CancellationToken);

        Assert.Contains("name=mask; filename=mask.png", handler.Body.Replace("\"", string.Empty));
    }

    [Fact]
    public async Task EditAsync_rejects_a_mask_that_is_not_base64()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var client = new OpenAIImageGenerationClient(
            new OpenAIOptions { ApiKey = "secret", BaseUrl = "https://api.example.test/v1" },
            new HttpClient(handler));

        await Assert.ThrowsAsync<ArgumentException>(() => ((IImageEditingClient)client).EditAsync(
            new ImageEditRequest("edit", [1, 2, 3], "image/png", Mask: "not base64!"),
            TestContext.Current.CancellationToken));
        Assert.Null(handler.Method);
    }

    [Fact]
    public async Task GenerateAsync_with_a_reference_sends_the_size()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"data":[{"b64_json":"aGVsbG8="}]}""", Encoding.UTF8, "application/json")
        });
        var client = new OpenAIImageGenerationClient(
            new OpenAIOptions { ApiKey = "secret", BaseUrl = "https://api.example.test/v1" },
            new HttpClient(handler));

        await client.GenerateAsync(
            new ImageGenerationRequest("scene", [new ReferenceAsset("ref", "image/png", Content: [1, 2, 3])], "16:9"),
            TestContext.Current.CancellationToken);

        Assert.Contains("name=size", handler.Body.Replace("\"", string.Empty));
        Assert.Contains("1536x1024", handler.Body);
    }

    [Theory]
    [InlineData("3:2", "1536x1024")]
    [InlineData("2:3", "1024x1536")]
    [InlineData("1:1", "1024x1024")]
    [InlineData("16:9", "1536x1024")]
    [InlineData("9:16", "1024x1536")]
    public async Task GenerateAsync_sends_the_size_of_a_supported_aspect_ratio(string ratio, string size)
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"data":[{"b64_json":"aGVsbG8="}]}""", Encoding.UTF8, "application/json")
        });
        var client = new OpenAIImageGenerationClient(
            new OpenAIOptions { ApiKey = "secret", BaseUrl = "https://api.example.test/v1" }, new HttpClient(handler));

        await client.GenerateAsync(new ImageGenerationRequest("bike", [], AspectRatio: ratio), TestContext.Current.CancellationToken);

        Assert.Contains($"\"size\":\"{size}\"", handler.Body);
    }

    [Theory]
    [InlineData("16:9", "3:2")]
    [InlineData("9:16", "2:3")]
    [InlineData("1:1", null)]
    public async Task GenerateAsync_names_an_approximated_aspect_ratio_in_the_warnings_of_the_result(string ratio, string? usedAs)
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"data":[{"b64_json":"aGVsbG8="}]}""", Encoding.UTF8, "application/json")
        });
        var client = new OpenAIImageGenerationClient(
            new OpenAIOptions { ApiKey = "secret", BaseUrl = "https://api.example.test/v1" }, new HttpClient(handler));

        var result = await client.GenerateAsync(new ImageGenerationRequest("bike", [], AspectRatio: ratio), TestContext.Current.CancellationToken);

        if (usedAs is null)
        {
            Assert.Empty(result.Warnings);
        }
        else
        {
            var warning = Assert.Single(result.Warnings);
            Assert.Contains(ratio, warning);
            Assert.Contains(usedAs, warning);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public async Task GenerateAsync_refuses_a_count_outside_one_to_four_before_any_request(int count)
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var client = new OpenAIImageGenerationClient(
            new OpenAIOptions { ApiKey = "secret", BaseUrl = "https://api.example.test/v1" }, new HttpClient(handler));

        await Assert.ThrowsAsync<ArgumentException>(() => client.GenerateAsync(
            new ImageGenerationRequest("bike", [], Count: count), TestContext.Current.CancellationToken));

        Assert.Equal(string.Empty, handler.Body);
    }

    [Fact]
    public async Task GenerateAsync_refuses_more_than_sixteen_references_before_any_request()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var client = new OpenAIImageGenerationClient(
            new OpenAIOptions { ApiKey = "secret", BaseUrl = "https://api.example.test/v1" }, new HttpClient(handler));
        var references = Enumerable.Range(0, 17).Select(_ => new ReferenceAsset("ref", "image/png", Content: [1, 2, 3])).ToArray();

        var error = await Assert.ThrowsAsync<ArgumentException>(() => client.GenerateAsync(
            new ImageGenerationRequest("bike", references), TestContext.Current.CancellationToken));

        Assert.Contains("16", error.Message);
        Assert.Equal(string.Empty, handler.Body);
    }

    [Fact]
    public async Task GenerateAsync_refuses_an_aspect_ratio_it_cannot_map_and_lists_the_accepted_ones()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var client = new OpenAIImageGenerationClient(
            new OpenAIOptions { ApiKey = "secret", BaseUrl = "https://api.example.test/v1" }, new HttpClient(handler));

        var error = await Assert.ThrowsAsync<ArgumentException>(() => client.GenerateAsync(
            new ImageGenerationRequest("bike", [], AspectRatio: "4:5"), TestContext.Current.CancellationToken));

        Assert.Contains("4:5", error.Message);
        Assert.Contains("1:1, 3:2, 2:3", error.Message);
        Assert.Equal(string.Empty, handler.Body);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GenerateAsync_runs_the_model_of_the_request(bool withReference)
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"data":[{"b64_json":"aGVsbG8="}]}""", Encoding.UTF8, "application/json")
        });
        var client = new OpenAIImageGenerationClient(
            new OpenAIOptions { ApiKey = "secret", BaseUrl = "https://api.example.test/v1", ImageModel = "configured-model" },
            new HttpClient(handler));
        ReferenceAsset[] references = withReference ? [new ReferenceAsset("ref", "image/png", Content: [1, 2, 3])] : [];

        var result = await client.GenerateAsync(
            new ImageGenerationRequest("scene", references) { ModelId = "other-model" }, TestContext.Current.CancellationToken);

        Assert.Contains("other-model", handler.Body);
        Assert.DoesNotContain("configured-model", handler.Body);
        Assert.Equal("other-model", result.ModelId);
    }

    [Fact]
    public async Task GenerateAsync_refuses_an_unusable_model_id_before_any_request()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var client = new OpenAIImageGenerationClient(
            new OpenAIOptions { ApiKey = "secret", BaseUrl = "https://api.example.test/v1" }, new HttpClient(handler));

        await Assert.ThrowsAsync<ArgumentException>(() => client.GenerateAsync(
            new ImageGenerationRequest("scene", []) { ModelId = "a model\n" }, TestContext.Current.CancellationToken));

        Assert.Null(handler.Method);
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public HttpMethod? Method { get; private set; }
        public string? AuthorizationScheme { get; private set; }
        public string? AuthorizationParameter { get; private set; }
        public string Body { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Method = request.Method;
            AuthorizationScheme = request.Headers.Authorization?.Scheme;
            AuthorizationParameter = request.Headers.Authorization?.Parameter;
            Body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            return responder(request);
        }
    }
}

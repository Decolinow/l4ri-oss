using System.Net;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Providers.GoogleGemini.Configuration;
using Lari.AI.Providers.GoogleGemini.Exceptions;
using Lari.AI.Providers.GoogleGemini.Media;
using Lari.AI.Providers.GoogleGemini.Tests;
using Lari.AI.Testing.Http;
using Xunit;
using static Lari.AI.Providers.GoogleGemini.Tests.GeminiTestSupport;

namespace Lari.AI.Providers.GoogleGemini.Tests;

public sealed class GeminiImageClientTests
{
    private static readonly byte[] Anchor = [1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1];
    private static readonly byte[] Second = [2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2];

    private static ImageGenerationRequest Request(
        IReadOnlyList<ReferenceAsset>? references = null, string? aspect = "9:16", int count = 1, string? quality = null, string? format = null)
        => new("A portrait in soft light", references ?? [], aspect, count, quality, format);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Interactions_SendsTheDocumentedPayloadWithTheAnchorFirst()
    {
        var handler = Script(RespondOk("interactions-image-success.json"));
        var client = ImageClient(handler);
        var references = new[]
        {
            new ReferenceAsset("key/second", "image/jpeg", "scene", Second),
            new ReferenceAsset("key/anchor", "image/png", "anchor", Anchor)
        };

        await client.GenerateAsync(Request(references), Token);

        var sent = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, sent.Method);
        Assert.Equal($"https://{ApiHost}{InteractionsPath}", sent.Uri!.ToString());
        Assert.Equal(ApiKey, sent.Header("x-goog-api-key"));
        Assert.Equal("2026-05-20", sent.Header("Api-Revision"));
        Assert.DoesNotContain(ApiKey, sent.Uri.ToString());
        using var body = Body(sent);
        var root = body.RootElement;
        Assert.Equal("gemini-nano-banana-2.1", root.GetProperty("model").GetString());
        Assert.False(root.GetProperty("store").GetBoolean());
        var input = root.GetProperty("input").EnumerateArray().ToArray();
        Assert.Equal(3, input.Length);
        Assert.Equal("text", input[0].GetProperty("type").GetString());
        Assert.Equal("A portrait in soft light", input[0].GetProperty("text").GetString());
        Assert.Equal(Convert.ToBase64String(Anchor), input[1].GetProperty("data").GetString());
        Assert.Equal("image/png", input[1].GetProperty("mime_type").GetString());
        Assert.Equal(Convert.ToBase64String(Second), input[2].GetProperty("data").GetString());
        var config = root.GetProperty("generation_config");
        Assert.Equal("9:16", config.GetProperty("image_config").GetProperty("aspect_ratio").GetString());
        Assert.Equal("1K", config.GetProperty("image_config").GetProperty("image_size").GetString());
        Assert.Equal("minimal", config.GetProperty("thinking_level").GetString());
        Assert.Equal("image", root.GetProperty("response_modalities")[0].GetString());
    }

    [Fact]
    public async Task Interactions_MapsTheAnswerUsageAndNotes()
    {
        var client = ImageClient(Script(RespondOk("interactions-image-success.json")));

        var result = await client.GenerateAsync(Request(), Token);

        var image = Assert.Single(result.Images);
        Assert.Equal("image/png", image.ContentType);
        Assert.Equal(Png, image.Content);
        Assert.Equal("v1_img_0001", image.ProviderRequestId);
        Assert.Equal("SynthID", image.Watermark);
        Assert.Equal("not_blocked", image.SafetyResult);
        Assert.Equal(new GenerationUsage(1290, 1120, 2410, ThinkingTokens: 24), image.Usage);
        Assert.Equal("google-gemini", result.ProviderName);
        Assert.Equal("gemini-nano-banana-2.1", result.ModelId);
    }

    [Fact]
    public async Task Interactions_ReadsTheModelOutputStepShape()
    {
        var response = $$"""{"id":"v1_img_steps","status":"completed","steps":[{"type":"model_output","content":[{"type":"image","mime_type":"image/png","data":"{{Convert.ToBase64String(Png)}}"}]}]}""";
        var handler = Script(_ => HttpResponses.Json(HttpStatusCode.OK, response));

        var result = await ImageClient(handler).GenerateAsync(Request(), Token);

        var image = Assert.Single(result.Images);
        Assert.Equal(Png, image.Content);
        Assert.Equal("v1_img_steps", image.ProviderRequestId);
    }

    [Fact]
    public async Task GenerateContent_UsesItsOwnPathAndShapeAndSkipsThoughtParts()
    {
        var handler = Script(RespondOk("generate-content-success.json"));
        var client = ImageClient(handler, Options(o => o.ImageApi = GeminiImageApi.GenerateContent));

        var result = await client.GenerateAsync(
            Request([new ReferenceAsset("key/anchor", "image/png", "anchor", Anchor)]), Token);

        var sent = Assert.Single(handler.Requests);
        Assert.Equal($"/v1beta/models/gemini-nano-banana-2.1:generateContent", sent.Uri!.AbsolutePath);
        Assert.Null(sent.Header("Api-Revision"));
        Assert.Equal(ApiKey, sent.Header("x-goog-api-key"));
        using var body = Body(sent);
        var parts = body.RootElement.GetProperty("contents")[0].GetProperty("parts").EnumerateArray().ToArray();
        Assert.Equal("A portrait in soft light", parts[0].GetProperty("text").GetString());
        Assert.Equal(Convert.ToBase64String(Anchor), parts[1].GetProperty("inline_data").GetProperty("data").GetString());
        var config = body.RootElement.GetProperty("generationConfig");
        Assert.Equal("9:16", config.GetProperty("imageConfig").GetProperty("aspectRatio").GetString());
        Assert.Equal("minimal", config.GetProperty("thinkingConfig").GetProperty("thinkingLevel").GetString());
        var image = Assert.Single(result.Images);
        Assert.Equal(Png, image.Content);
        Assert.Equal("resp_img_0002", image.ProviderRequestId);
        Assert.Equal(new GenerationUsage(300, 1120, 1480, ThinkingTokens: 60), image.Usage);
    }

    [Fact]
    public async Task DefaultThinkingLevelSendsNoThinkingConfig()
    {
        var handler = Script(RespondOk("interactions-image-success.json"));

        await ImageClient(handler, Options(o => o.ThinkingLevel = "default")).GenerateAsync(Request(), Token);

        using var body = Body(handler.Requests[0]);
        Assert.False(body.RootElement.GetProperty("generation_config").TryGetProperty("thinking_level", out _));
    }

    [Theory]
    [InlineData(GeminiImageApi.Interactions, "generation_config", "thinking_level", false, "minimal", "low")]
    [InlineData(GeminiImageApi.Interactions, "generation_config", "thinking_level", false, "medium", "low")]
    [InlineData(GeminiImageApi.Interactions, "generation_config", "thinking_level", false, "high", "high")]
    [InlineData(GeminiImageApi.GenerateContent, "generationConfig", "thinkingConfig", true, "minimal", "low")]
    [InlineData(GeminiImageApi.GenerateContent, "generationConfig", "thinkingConfig", true, "medium", "low")]
    [InlineData(GeminiImageApi.GenerateContent, "generationConfig", "thinkingConfig", true, "high", "high")]
    public async Task Gemini3ProImage_UsesSupportedThinkingLevel(
        GeminiImageApi api, string generationConfig, string thinkingKey, bool nestedThinking, string configuredLevel, string expectedLevel)
    {
        var handler = Script(RespondOk(api == GeminiImageApi.Interactions
            ? "interactions-image-success.json"
            : "generate-content-success.json"));
        var options = Options(o =>
        {
            o.ImageModel = "gemini-3-pro-image";
            o.ImageApi = api;
            o.ThinkingLevel = configuredLevel;
        });

        await ImageClient(handler, options).GenerateAsync(Request(), Token);

        using var body = Body(handler.Requests[0]);
        var generation = body.RootElement.GetProperty(generationConfig);
        var level = nestedThinking
            ? generation.GetProperty(thinkingKey).GetProperty("thinkingLevel").GetString()
            : generation.GetProperty(thinkingKey).GetString();
        Assert.Equal(expectedLevel, level);
    }

    [Fact]
    public async Task QualityMapsToTheImageSizeWithinTheCeiling()
    {
        var handler = Script(RespondOk("interactions-image-success.json"));
        var client = ImageClient(handler);

        await client.GenerateAsync(Request(quality: "2k"), Token);
        await client.GenerateAsync(Request(quality: "low"), Token);

        using var first = Body(handler.Requests[0]);
        using var second = Body(handler.Requests[1]);
        Assert.Equal("2K", first.RootElement.GetProperty("generation_config").GetProperty("image_config").GetProperty("image_size").GetString());
        Assert.Equal("1K", second.RootElement.GetProperty("generation_config").GetProperty("image_config").GetProperty("image_size").GetString());
    }

    [Fact]
    public async Task ASizeAboveTheHostCeilingIsRefusedBeforeTheNetwork()
    {
        var handler = Script(RespondOk("interactions-image-success.json"));
        var client = ImageClient(handler);

        await Assert.ThrowsAsync<ArgumentException>(() => client.GenerateAsync(Request(quality: "4K"), Token));

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task ARaisedCeilingAllowsLargerSizes()
    {
        var handler = Script(RespondOk("interactions-image-success.json"));

        await ImageClient(handler, Options(o => o.MaxImageSize = "4K")).GenerateAsync(Request(quality: "4K"), Token);

        using var body = Body(handler.Requests[0]);
        Assert.Equal("4K", body.RootElement.GetProperty("generation_config").GetProperty("image_config").GetProperty("image_size").GetString());
    }

    [Fact]
    public async Task AModelThatOffersOnly1KRefusesLargerSizes()
    {
        var handler = Script(RespondOk("interactions-image-success.json"));
        var client = ImageClient(handler, Options(o => o.ImageModel = "gemini-3.1-flash-lite-image"));

        await Assert.ThrowsAsync<ArgumentException>(() => client.GenerateAsync(Request(quality: "2K"), Token));

        Assert.Empty(handler.Requests);
    }

    public static TheoryData<string> InvalidRequests() => new() { "blank-prompt", "bad-aspect", "count-zero", "count-too-many", "format", "quality", "too-many-references", "unmaterialized", "bad-reference-type" };

    [Theory]
    [MemberData(nameof(InvalidRequests))]
    public async Task InvalidRequestsFailBeforeTheNetwork(string scenario)
    {
        var handler = Script(RespondOk("interactions-image-success.json"));
        var client = ImageClient(handler);
        var tooMany = Enumerable.Range(0, 15).Select(i => new ReferenceAsset($"k{i}", "image/png", null, Anchor)).ToArray();
        var request = scenario switch
        {
            "blank-prompt" => Request() with { Prompt = " " },
            "bad-aspect" => Request(aspect: "7:5"),
            "count-zero" => Request(count: 0),
            "count-too-many" => Request(count: 5),
            "format" => Request(format: "webp"),
            "quality" => Request(quality: "ultra"),
            "too-many-references" => Request(tooMany),
            "unmaterialized" => Request([new ReferenceAsset("key/anchor", "image/png", "anchor")]),
            _ => Request([new ReferenceAsset("key/x", "image/gif", null, Anchor)])
        };

        await Assert.ThrowsAsync<ArgumentException>(() => client.GenerateAsync(request, Token));

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task AReferenceIsNeverDroppedOrIgnored_UnmaterializedNamesTheKey()
    {
        var client = ImageClient(Script(RespondOk("interactions-image-success.json")));

        var exception = await Assert.ThrowsAsync<ArgumentException>(() => client.GenerateAsync(
            Request([new ReferenceAsset("tenants/t1/refs/anchor.png", "image/png", "anchor")]), Token));

        Assert.Contains("tenants/t1/refs/anchor.png", exception.Message);
    }

    [Fact]
    public async Task Edit_SendsPromptAndImageAndRefusesAMask()
    {
        var handler = Script(RespondOk("interactions-image-success.json"));
        var client = ImageClient(handler);

        var result = await ((IImageEditingClient)client).EditAsync(
            new ImageEditRequest("Make the sky pink", Anchor, "image/png"), Token);

        Assert.Single(result.Images);
        using var body = Body(handler.Requests[0]);
        var input = body.RootElement.GetProperty("input").EnumerateArray().ToArray();
        Assert.Equal(2, input.Length);
        Assert.Equal(Convert.ToBase64String(Anchor), input[1].GetProperty("data").GetString());

        var exception = await Assert.ThrowsAsync<ArgumentException>(() => client.EditAsync(
            new ImageEditRequest("Make the sky pink", Anchor, "image/png", Mask: "mask-key"), Token));
        Assert.Contains("mask", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task CountGreaterThanOneMakesOneCallPerImageWithItsOwnUsage()
    {
        var handler = Script(RespondOk("interactions-image-success.json"));
        var client = ImageClient(handler);

        var result = await client.GenerateAsync(Request(count: 2), Token);

        Assert.Equal(2, result.Images.Count);
        Assert.Equal(2, handler.Requests.Count);
        Assert.All(result.Images, image => Assert.Equal(2410, image.Usage!.TotalTokens));
    }

    [Fact]
    public async Task AFailureOfALaterImageFailsTheRequestAndSaysHowManyWereBilled()
    {
        var handler = Script(RespondOk("interactions-image-success.json"), Respond(HttpStatusCode.BadRequest, "error-400.json"));
        var client = ImageClient(handler);

        var exception = await Assert.ThrowsAsync<GeminiException>(() => client.GenerateAsync(Request(count: 2), Token));

        Assert.Equal(GeminiErrorCategory.InvalidRequest, exception.Category);
        Assert.Contains("1 of 2", exception.Message);
    }

    [Fact]
    public async Task TheImagesAlreadyPaidForTravelWithTheFailureOfALaterOne()
    {
        var handler = Script(
            RespondOk("interactions-image-success.json"),
            RespondOk("interactions-image-success.json"),
            Respond(HttpStatusCode.BadRequest, "error-400.json"));

        var exception = await Assert.ThrowsAsync<GeminiException>(() => ImageClient(handler).GenerateAsync(Request(count: 3), Token));

        Assert.NotNull(exception.PartialResult);
        Assert.Equal(2, exception.PartialResult!.Images.Count);
        Assert.All(exception.PartialResult.Images, image => Assert.NotEmpty(image.Content));
        Assert.Equal("google-gemini", exception.PartialResult.ProviderName);
    }

    [Fact]
    public async Task AFailureOfTheFirstImageHasNoPartialResult()
    {
        var handler = Script(Respond(HttpStatusCode.BadRequest, "error-400.json"));

        var exception = await Assert.ThrowsAsync<GeminiException>(() => ImageClient(handler).GenerateAsync(Request(count: 2), Token));

        Assert.Null(exception.PartialResult);
    }

    [Theory]
    [InlineData("interactions-image-blocked.json", 200)]
    [InlineData("error-400-safety.json", 400)]
    public async Task ASafetyRefusalIsPermanentAndNotRetried_Interactions(string fixture, int status)
    {
        var handler = Script(Respond((HttpStatusCode)status, fixture));

        var exception = await Assert.ThrowsAsync<GeminiException>(() => ImageClient(handler).GenerateAsync(Request(), Token));

        AssertSafety(exception);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("generate-content-prompt-blocked.json")]
    [InlineData("generate-content-image-safety.json")]
    public async Task ASafetyRefusalIsPermanentAndNotRetried_GenerateContent(string fixture)
    {
        var handler = Script(RespondOk(fixture));
        var client = ImageClient(handler, Options(o => o.ImageApi = GeminiImageApi.GenerateContent));

        var exception = await Assert.ThrowsAsync<GeminiException>(() => client.GenerateAsync(Request(), Token));

        AssertSafety(exception);
        Assert.Single(handler.Requests);
    }

    private static void AssertSafety(GeminiException exception)
    {
        Assert.Equal(GeminiErrorCategory.SafetyBlocked, exception.Category);
        Assert.Equal("safety_blocked", exception.Code);
        Assert.False(exception.IsRetryable);
        Assert.False(exception.IsOutcomeUnknown);
    }

    [Fact]
    public async Task ATextOnlyAnswerIsNoOutput()
    {
        var client = ImageClient(
            Script(RespondOk("generate-content-text-only.json")), Options(o => o.ImageApi = GeminiImageApi.GenerateContent));

        var exception = await Assert.ThrowsAsync<GeminiException>(() => client.GenerateAsync(Request(), Token));

        Assert.Equal("no_output", exception.Code);
        Assert.Contains("I cannot draw that.", exception.Message);
        Assert.False(exception.IsRetryable);
    }

    [Fact]
    public async Task Quota429IsRetriedAfterRetryAfterThenSucceeds()
    {
        var handler = Script(
            _ => WithRetryAfter(Fixture(HttpStatusCode.TooManyRequests, "error-429.json"), TimeSpan.Zero),
            RespondOk("interactions-image-success.json"));

        var result = await ImageClient(handler).GenerateAsync(Request(), Token);

        Assert.Single(result.Images);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task APersistentQuotaFailureStopsAfterTheRetryLimitAndIsRetryableLater()
    {
        var handler = Script(Respond(HttpStatusCode.TooManyRequests, "error-429.json"));

        var exception = await Assert.ThrowsAsync<GeminiException>(() => ImageClient(handler).GenerateAsync(Request(), Token));

        Assert.Equal("quota_rejected", exception.Code);
        Assert.True(exception.IsRetryable);
        Assert.Equal(HttpStatusCode.TooManyRequests, exception.StatusCode);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task ALongRetryAfterIsNotSleptAndTheQuotaErrorCarriesIt()
    {
        var handler = Script(_ => WithRetryAfter(Fixture(HttpStatusCode.TooManyRequests, "error-429.json"), TimeSpan.FromHours(2)));

        var exception = await Assert.ThrowsAsync<GeminiException>(() => ImageClient(handler).GenerateAsync(Request(), Token));

        Assert.Equal("quota_rejected", exception.Code);
        Assert.Equal(TimeSpan.FromHours(2), exception.RetryAfter);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ServerErrorsAreRetriedThenSurfaceAsUnavailable()
    {
        var recovers = Script(Respond(HttpStatusCode.ServiceUnavailable, "error-503.json"), RespondOk("interactions-image-success.json"));
        var fails = Script(Respond(HttpStatusCode.ServiceUnavailable, "error-503.json"));

        var result = await ImageClient(recovers).GenerateAsync(Request(), Token);
        var exception = await Assert.ThrowsAsync<GeminiException>(() => ImageClient(fails).GenerateAsync(Request(), Token));

        Assert.Single(result.Images);
        Assert.Equal("unavailable", exception.Code);
        Assert.True(exception.IsRetryable);
        Assert.Equal(3, fails.Requests.Count);
    }

    [Theory]
    [InlineData(400, "error-400.json", "invalid_request")]
    [InlineData(403, "error-403.json", "unauthorized")]
    public async Task ClientErrorsArePermanentAndNotRetried(int status, string fixture, string code)
    {
        var handler = Script(Respond((HttpStatusCode)status, fixture));

        var exception = await Assert.ThrowsAsync<GeminiException>(() => ImageClient(handler).GenerateAsync(Request(), Token));

        Assert.Equal(code, exception.Code);
        Assert.False(exception.IsRetryable);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ATimeoutAfterTheRequestWasSentIsAnUnknownOutcomeAndNeverReplayed()
    {
        var handler = Script(_ => throw new TaskCanceledException("deadline"));

        var exception = await Assert.ThrowsAsync<GeminiException>(() => ImageClient(handler).GenerateAsync(Request(), Token));

        Assert.True(exception.IsOutcomeUnknown);
        Assert.Equal("outcome_unknown", exception.Code);
        Assert.False(exception.IsRetryable);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ATransportFailureAfterConnectingIsUnknownButBeforeConnectingIsRetried()
    {
        var reset = Script(_ => throw new HttpRequestException(HttpRequestError.ResponseEnded, "connection reset"));
        var refused = Script(_ => throw new HttpRequestException(HttpRequestError.ConnectionError, "refused"));

        var unknown = await Assert.ThrowsAsync<GeminiException>(() => ImageClient(reset).GenerateAsync(Request(), Token));
        var unavailable = await Assert.ThrowsAsync<GeminiException>(() => ImageClient(refused).GenerateAsync(Request(), Token));

        Assert.True(unknown.IsOutcomeUnknown);
        Assert.Single(reset.Requests);
        Assert.False(unavailable.IsOutcomeUnknown);
        Assert.Equal("unavailable", unavailable.Code);
        Assert.Equal(3, refused.Requests.Count);
    }

    [Fact]
    public async Task ACallerCancellationIsNotWrapped()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var handler = Script(RespondOk("interactions-image-success.json"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => ImageClient(handler).GenerateAsync(Request(), cancelled.Token));
    }

    [Fact]
    public async Task AnOversizedAnswerIsRefusedWhetherDeclaredOrStreamed()
    {
        var options = Options(o => o.MaxResponseBytes = 200);
        var declared = Script(_ => HttpResponses.Json(HttpStatusCode.OK, new string('x', 5000)));
        var streamed = Script(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new MemoryStream(new byte[5000])) };
            return response;
        });

        var first = await Assert.ThrowsAsync<GeminiException>(() => ImageClient(declared, options).GenerateAsync(Request(), Token));
        var second = await Assert.ThrowsAsync<GeminiException>(() => ImageClient(streamed, options).GenerateAsync(Request(), Token));

        Assert.Equal("response_too_large", first.Code);
        Assert.Equal("response_too_large", second.Code);
        Assert.False(first.IsRetryable);
    }

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task ARedirectIsRefusedAndNeverFollowed(int status)
    {
        var handler = Script(_ =>
        {
            var response = new HttpResponseMessage((HttpStatusCode)status);
            response.Headers.Location = new Uri("https://evil.example/steal");
            return response;
        });

        var exception = await Assert.ThrowsAsync<GeminiException>(() => ImageClient(handler).GenerateAsync(Request(), Token));

        Assert.Equal("redirect_refused", exception.Code);
        Assert.Single(handler.Requests);
        Assert.DoesNotContain(handler.Requests, r => r.Uri!.Host == "evil.example");
    }

    [Fact]
    public async Task MalformedJsonIsAnInvalidResponseThatIsNotReplayed()
    {
        var handler = Script(RespondOk("malformed.json"));

        var exception = await Assert.ThrowsAsync<GeminiException>(() => ImageClient(handler).GenerateAsync(Request(), Token));

        Assert.Equal("invalid_response", exception.Code);
        Assert.True(exception.IsOutcomeUnknown);
        Assert.False(exception.IsRetryable);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ImageDataThatIsNotAnImageIsRefused()
    {
        var notAnImage = Convert.ToBase64String("<html>not an image at all</html>"u8.ToArray());
        var handler = Script(_ => HttpResponses.Json(
            HttpStatusCode.OK, $$"""{"id":"x","status":"completed","outputs":[{"type":"image","mime_type":"image/png","data":"{{notAnImage}}"}]}"""));

        var exception = await Assert.ThrowsAsync<GeminiException>(() => ImageClient(handler).GenerateAsync(Request(), Token));

        Assert.Equal("invalid_response", exception.Code);
    }

    [Fact]
    public async Task TheKeyNeverAppearsInAnErrorMessage()
    {
        var echo = Script(_ => HttpResponses.Json(
            HttpStatusCode.BadRequest,
            $$$"""{"error":{"code":400,"message":"Bad request with key {{{ApiKey}}} and prefix {{{ApiKey[..8]}}}","status":"INVALID_ARGUMENT"}}"""));
        var transport = Script(_ => throw new HttpRequestException(HttpRequestError.ResponseEnded, $"reset while sending {ApiKey}"));

        var invalid = await Assert.ThrowsAsync<GeminiException>(() => ImageClient(echo).GenerateAsync(Request(), Token));
        var unknown = await Assert.ThrowsAsync<GeminiException>(() => ImageClient(transport).GenerateAsync(Request(), Token));

        foreach (var exception in new[] { invalid, unknown })
        {
            Assert.DoesNotContain(ApiKey, exception.ToString());
            Assert.DoesNotContain(ApiKey[..8], exception.Message);
            Assert.Contains("[redacted]", exception.Message);
        }
    }

    [Fact]
    public async Task TheRequestBodyOverTheCapIsRefusedBeforeTheNetwork()
    {
        var handler = Script(RespondOk("interactions-image-success.json"));
        var big = new ReferenceAsset("k", "image/png", "anchor", new byte[300]);

        await Assert.ThrowsAsync<ArgumentException>(
            () => ImageClient(handler, Options(o => o.MaxRequestBytes = 200)).GenerateAsync(Request([big]), Token));

        Assert.Empty(handler.Requests);
    }

[Fact]
    public async Task ARequestModel_RunsThatModelAndReportsIt_WithoutChangingTheConfiguredOne()
    {
        var handler = Script(RespondOk("interactions-image-success.json"), RespondOk("interactions-image-success.json"));
        var client = ImageClient(handler, Options(o => o.ImageModel = "gemini-3.1-flash-lite-image"));

        var pro = await client.GenerateAsync(Request(quality: "2K") with { ModelId = "gemini-3-pro-image" }, Token);
        var configured = await client.GenerateAsync(Request(), Token);

        Assert.Equal("gemini-3-pro-image", pro.ModelId);
        using var first = Body(handler.Requests[0]);
        Assert.Equal("gemini-3-pro-image", first.RootElement.GetProperty("model").GetString());
        Assert.Equal("2K", first.RootElement.GetProperty("generation_config").GetProperty("image_config").GetProperty("image_size").GetString());
        Assert.Equal($"https://{ApiHost}{InteractionsPath}", handler.Requests[0].Uri!.ToString());
        Assert.Equal("gemini-3.1-flash-lite-image", configured.ModelId);
    }

    [Fact]
    public async Task ARequestModel_TakesTheSurfaceOfThatModel()
    {
        var handler = Script(RespondOk("generate-content-success.json"));
        var client = ImageClient(handler);

        var result = await client.GenerateAsync(Request() with { ModelId = "gemini-3.1-flash-lite-image" }, Token);

        Assert.Equal("gemini-3.1-flash-lite-image", result.ModelId);
        Assert.Equal("/v1beta/models/gemini-3.1-flash-lite-image:generateContent", Assert.Single(handler.Requests).Uri!.AbsolutePath);
    }

    [Fact]
    public async Task AnExplicitImageApi_IsKeptForARequestModel_AndNeverSwitchedSilently()
    {
        var handler = Script(RespondOk("generate-content-success.json"));
        var configured = GeminiOptionsBuilder.Build(new Dictionary<string, string>
        {
            ["ApiKey"] = ApiKey,
            ["ImageApi"] = "generate-content",
            ["ImageModel"] = "gemini-3.1-flash-lite-image"
        });
        var client = new GeminiImageClient(configured, new HttpClient(handler));

        var result = await client.GenerateAsync(Request() with { ModelId = "gemini-3-pro-image" }, Token);

        Assert.Equal("gemini-3-pro-image", result.ModelId);
        var sent = Assert.Single(handler.Requests);
        Assert.Equal("/v1beta/models/gemini-3-pro-image:generateContent", sent.Uri!.AbsolutePath);
    }

    [Fact]
    public async Task AnExplicitInteractionsApi_IsKeptEvenForTheGenerateContentOnlyModel()
    {
        var handler = Script(RespondOk("interactions-image-success.json"));
        var client = ImageClient(handler, Options(o => o.ImageApi = GeminiImageApi.Interactions));

        await client.GenerateAsync(Request() with { ModelId = "gemini-3.1-flash-lite-image" }, Token);

        Assert.Equal(InteractionsPath, Assert.Single(handler.Requests).Uri!.AbsolutePath);
    }

    [Fact]
    public async Task AFailedCall_NamesTheModelAndTheApi_AndLogsTheStatusAndTheBoundedBodyWithoutTheKey()
    {
        var handler = Script(Respond(HttpStatusCode.BadRequest, "error-400.json"));
        var logger = new CapturingLogger();
        var client = new GeminiImageClient(
            Options(o => o.ImageApi = GeminiImageApi.GenerateContent), new HttpClient(handler), logger);

        var exception = await Assert.ThrowsAsync<GeminiException>(
            () => client.GenerateAsync(Request() with { ModelId = "gemini-3-pro-image" }, Token));

        Assert.Equal("invalid_request", exception.Code);
        Assert.Contains("gemini-3-pro-image", exception.Message);
        Assert.Contains("generate-content", exception.Message);
        Assert.Contains("Invalid value at generation_config", exception.Message);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Warning, entry.Level);
        Assert.Contains("gemini-3-pro-image", entry.Text);
        Assert.Contains("generate-content", entry.Text);
        Assert.Contains("400", entry.Text);
        Assert.Contains("Invalid value at generation_config", entry.Text);
        Assert.DoesNotContain(ApiKey, entry.Text);
    }

    private sealed class CapturingLogger : Microsoft.Extensions.Logging.ILogger
    {
        public List<(Microsoft.Extensions.Logging.LogLevel Level, string Text)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }

    [Fact]
    public async Task ARequestModel_IsCheckedAgainstTheSizesAndTheCeilingsOfThatModel()
    {
        var handler = Script(RespondOk("interactions-image-success.json"));
        var client = ImageClient(handler, Options(o => o.MaxImageSize = "2K"));

        await Assert.ThrowsAsync<ArgumentException>(() => client.GenerateAsync(Request(quality: "2K") with { ModelId = "gemini-3.1-flash-lite-image" }, Token));
        await Assert.ThrowsAsync<ArgumentException>(() => client.GenerateAsync(Request(quality: "4K") with { ModelId = "gemini-3-pro-image" }, Token));

        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("../models/other")]
    [InlineData("model with space")]
    [InlineData("gemini-3-pro-image?key=1")]
    public async Task ARequestModelThatIsNotAModelId_IsRefusedBeforeTheNetwork(string model)
    {
        var handler = Script(RespondOk("interactions-image-success.json"));

        await Assert.ThrowsAsync<ArgumentException>(() => ImageClient(handler).GenerateAsync(Request() with { ModelId = model }, Token));

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task ABlankRequestModel_KeepsTheConfiguredModel()
    {
        var handler = Script(RespondOk("interactions-image-success.json"));

        var result = await ImageClient(handler).GenerateAsync(Request() with { ModelId = " " }, Token);

        Assert.Equal("gemini-nano-banana-2.1", result.ModelId);
    }

    private static HttpResponseMessage WithRetryAfter(HttpResponseMessage response, TimeSpan delay)
    {
        response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(delay);
        return response;
    }
}

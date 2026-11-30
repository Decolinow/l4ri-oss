using System.Net;
using Lari.AI.Testing.Http;
using Xunit;

namespace Lari.AI.Social.Meta.Tests.Application;

/// <summary>Normalised errors of the Facebook Page adapter.</summary>
public sealed class FacebookErrorMappingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static HttpResponseMessage GraphError(int code, string message = "Something failed", HttpStatusCode status = HttpStatusCode.BadRequest)
        => HttpResponses.Json(status, $$$"""{"error":{"message":"{{{message}}}","type":"OAuthException","code":{{{code}}},"fbtrace_id":"abc"}}""");

    private static async Task<Lari.AI.Social.Domain.PublishResult> PublishTextAsync(HttpResponseMessage response)
    {
        var harness = new FacebookHarness(_ => response);
        return await harness.Adapter.PublishAsync(FacebookHarness.Content("Hello"), Ct);
    }

    [Theory]
    [InlineData(100, "facebook_invalid_parameter", false)]
    [InlineData(1363040, "facebook_video_spec_unsupported", false)]
    [InlineData(1363127, "facebook_video_spec_unsupported", false)]
    [InlineData(1363128, "facebook_video_spec_unsupported", false)]
    [InlineData(1363129, "facebook_video_spec_unsupported", false)]
    [InlineData(190, "facebook_token_invalid", false)]
    [InlineData(10, "facebook_permission_missing", false)]
    [InlineData(200, "facebook_permission_missing", false)]
    [InlineData(299, "facebook_permission_missing", false)]
    [InlineData(4, "facebook_rate_limited", true)]
    [InlineData(17, "facebook_rate_limited", true)]
    [InlineData(32, "facebook_rate_limited", true)]
    [InlineData(613, "facebook_rate_limited", true)]
    public async Task AGraphErrorCode_IsMappedToAStableCode_WithTheRightRetryDecision(int graphCode, string expected, bool retryable)
    {
        var result = await PublishTextAsync(GraphError(graphCode, "Facebook says no"));

        Assert.False(result.IsSuccess);
        Assert.Equal(expected, result.ErrorCode);
        Assert.Equal(retryable, result.Retryable);
        Assert.Contains("Facebook says no", result.ErrorDescription);
        Assert.Contains(graphCode.ToString(), result.ErrorDescription);
    }

    [Theory]
    [InlineData(12345)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(300)]
    public async Task AnUnknownGraphCode_KeepsTheHttpStatus_IsNotRetryable_AndCarriesTheRawText(int graphCode)
    {
        var result = await PublishTextAsync(GraphError(graphCode, "Odd failure", HttpStatusCode.InternalServerError));

        Assert.Equal("server_error", result.ErrorCode);
        Assert.Equal(500, result.HttpStatus);
        Assert.False(result.Retryable);
        Assert.Contains("Odd failure", result.ErrorDescription);
    }

    [Fact]
    public async Task ANonJsonError_KeepsTheHttpStatus_AndIsNotRetryable()
    {
        var result = await PublishTextAsync(HttpResponses.Json(HttpStatusCode.BadGateway, "<html>Bad gateway</html>"));

        Assert.Equal("server_error", result.ErrorCode);
        Assert.False(result.Retryable);
        Assert.Equal("HTTP 502: <html>Bad gateway</html>", result.ErrorDescription);
    }

    [Fact]
    public async Task TheRawText_IsBounded()
    {
        var result = await PublishTextAsync(HttpResponses.Json(HttpStatusCode.BadRequest, new string('x', 50_000)));

        Assert.Equal("invalid_request", result.ErrorCode);
        Assert.Equal(1_000, result.ErrorDescription!.Length);
    }

    [Fact]
    public async Task AKnownCodeWithAHugeMessage_IsBoundedToo()
    {
        var result = await PublishTextAsync(GraphError(100, new string('y', 50_000)));

        Assert.Equal("facebook_invalid_parameter", result.ErrorCode);
        Assert.True(result.ErrorDescription!.Length <= 1_000);
    }

    [Theory]
    [InlineData("OffsetInvalidError", "facebook_upload_failed", true)]
    [InlineData("PartialRequestError", "facebook_upload_failed", true)]
    [InlineData("ProcessingFailedError", "facebook_processing_failed", false)]
    public async Task ANamedUploadError_IsMapped_FromDebugInfoOrErrorType(string name, string expected, bool retryable)
    {
        foreach (var body in new[]
        {
            $$$"""{"debug_info":{"type":"{{{name}}}","message":"Upload went wrong"}}""",
            $$$"""{"error":{"type":"{{{name}}}","message":"Upload went wrong","code":1}}""",
        })
        {
            var server = new FacebookReelServer();
            server.Upload.Clear();
            server.Upload.Enqueue(FacebookReelServer.Json(body, HttpStatusCode.BadRequest));
            var harness = new FacebookHarness(server.Respond);
            harness.Storage.Add("vid-1", "video/mp4", [1, 2, 3]);

            var result = await harness.Adapter.PublishAsync(
                FacebookHarness.Content("Reel", ["vid-1"], "idem-1", ("facebook.format", "reel")), Ct);

            Assert.Equal(expected, result.ErrorCode);
            Assert.Equal(retryable, result.Retryable);
            Assert.Contains("Upload went wrong", result.ErrorDescription);
            Assert.DoesNotContain("FINISH", server.Calls);
        }
    }

    [Theory]
    [InlineData(1363040)]
    [InlineData(1363127)]
    [InlineData(1363128)]
    [InlineData(1363129)]
    public async Task AReelSpecErrorOnStart_IsPermanent_AndDoesNotUpload(int graphCode)
    {
        var server = new FacebookReelServer();
        server.Start.Clear();
        server.Start.Enqueue(GraphError(graphCode, "Video spec"));
        var harness = new FacebookHarness(server.Respond);
        harness.Storage.Add("vid-1", "video/mp4", [1, 2, 3]);

        var result = await harness.Adapter.PublishAsync(
            FacebookHarness.Content("Reel", ["vid-1"], "idem-1", ("facebook.format", "reel")), Ct);

        Assert.Equal("facebook_video_spec_unsupported", result.ErrorCode);
        Assert.False(result.Retryable);
        Assert.Equal(["START"], server.Calls);
    }

    [Fact]
    public async Task AMissingRequiredParameterOnFinish_Is100_AndPermanent()
    {
        var server = new FacebookReelServer();
        server.Finish.Clear();
        server.Finish.Enqueue(GraphError(100, "Missing required parameter"));
        var harness = new FacebookHarness(server.Respond);
        harness.Storage.Add("vid-1", "video/mp4", [1, 2, 3]);

        var result = await harness.Adapter.PublishAsync(
            FacebookHarness.Content("Reel", ["vid-1"], "idem-1", ("facebook.format", "reel")), Ct);

        Assert.Equal("facebook_invalid_parameter", result.ErrorCode);
        Assert.False(result.Retryable);
    }

    [Fact]
    public async Task ThePageToken_NeverAppearsInAFailure_EvenWhenFacebookEchoesIt()
    {
        var token = FacebookHarness.Token;
        var echoes = new[]
        {
            GraphError(190, $"Invalid OAuth access token {token}"),
            GraphError(12345, $"Bad request: access_token={token}&x=1", HttpStatusCode.InternalServerError),
            HttpResponses.Json(HttpStatusCode.BadRequest, $$$"""{"access_token":"{{{token}}}","note":"Authorization: Bearer {{{token}}}"}"""),
            HttpResponses.Json(HttpStatusCode.BadRequest, $"raw text with OAuth {token} inside"),
        };

        foreach (var echo in echoes)
        {
            var result = await PublishTextAsync(echo);

            Assert.False(result.IsSuccess);
            Assert.DoesNotContain(token, result.ErrorDescription);
            Assert.DoesNotContain(token, result.ErrorCode);
        }
    }

    [Fact]
    public async Task ThePageToken_NeverAppearsInATransportFailure()
    {
        var harness = new FacebookHarness(_ => throw new HttpRequestException(HttpRequestError.ConnectionError, $"failed calling /feed?access_token={FacebookHarness.Token}"));

        var result = await harness.Adapter.PublishAsync(FacebookHarness.Content("Hello"), Ct);

        Assert.Equal("transport_error", result.ErrorCode);
        Assert.DoesNotContain(FacebookHarness.Token, result.ErrorDescription);
    }

    [Fact]
    public async Task ThePageToken_NeverAppearsInAReelFailure()
    {
        var server = new FacebookReelServer();
        server.Upload.Clear();
        server.Upload.Enqueue(FacebookReelServer.Json(
            $$$"""{"debug_info":{"type":"PartialRequestError","message":"Authorization: OAuth {{{FacebookHarness.Token}}}"}}""",
            HttpStatusCode.BadRequest));
        var harness = new FacebookHarness(server.Respond);
        harness.Storage.Add("vid-1", "video/mp4", [1, 2, 3]);

        var result = await harness.Adapter.PublishAsync(
            FacebookHarness.Content("Reel", ["vid-1"], "idem-1", ("facebook.format", "reel")), Ct);

        Assert.Equal("facebook_upload_failed", result.ErrorCode);
        Assert.DoesNotContain(FacebookHarness.Token, result.ErrorDescription);
    }

    [Fact]
    public async Task AFailedPublish_IsNotRetriedByTheAdapterItself()
    {
        var harness = new FacebookHarness(_ => GraphError(4, "Too many calls"));

        var result = await harness.Adapter.PublishAsync(FacebookHarness.Content("Hello"), Ct);

        Assert.True(result.Retryable);
        Assert.Single(harness.Requests);
    }
}

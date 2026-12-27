using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Lari.AI.Social.Domain;
using Lari.AI.Social.Meta.Ports;
using Lari.AI.Testing.Http;
using Xunit;

namespace Lari.AI.Social.Meta.Tests.Application;

/// <summary>
/// The <c>video</c> format: a regular long video posted to <c>/{page-id}/videos</c>, by multipart upload or by <c>file_url</c>. The
/// part name <c>source</c>, the bearer header, the size limit, the scheduling fields and the response shape are to be confirmed in the
/// live run; these tests pin what the adapter sends.
/// </summary>
public sealed class FacebookVideoPublishingTests
{
    private static readonly byte[] Clip = [0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70, 0x0D, 0x0A, 0x2D, 0x2D];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record Part(string Name, string? FileName, string? ContentType, byte[] Content);

    private static List<Part> ParseMultipart(Lari.AI.Testing.Http.RecordedRequest request)
    {
        var contentType = request.Header("Content-Type")!;
        Assert.StartsWith("multipart/form-data", contentType, StringComparison.Ordinal);
        var boundary = Regex.Match(contentType, "boundary=\"?([^\";]+)\"?").Groups[1].Value;
        Assert.NotEmpty(boundary);

        var text = Encoding.Latin1.GetString(request.BodyBytes);
        var parts = new List<Part>();
        foreach (var raw in text.Split("--" + boundary))
        {
            var section = raw.StartsWith("\r\n", StringComparison.Ordinal) ? raw[2..] : raw;
            if (section.Length == 0 || section.StartsWith("--", StringComparison.Ordinal))
            {
                continue;
            }

            var split = section.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            var headers = section[..split];
            var content = section[(split + 4)..];
            Assert.EndsWith("\r\n", content, StringComparison.Ordinal);
            content = content[..^2];
            var name = Regex.Match(headers, "name=\"?([^\";\r\n]+)\"?").Groups[1].Value;
            var file = Regex.Match(headers, "filename=\"?([^\";\r\n]+)\"?");
            var type = Regex.Match(headers, "Content-Type: ([^\r\n]+)", RegexOptions.IgnoreCase);
            parts.Add(new Part(
                name,
                file.Success ? file.Groups[1].Value : null,
                type.Success ? type.Groups[1].Value : null,
                Encoding.Latin1.GetBytes(content)));
        }

        return parts;
    }

    private static string Field(List<Part> parts, string name)
        => Encoding.UTF8.GetString(Assert.Single(parts, part => part.Name == name).Content);

    private static FacebookHarness Create(
        Func<HttpRequestMessage, HttpResponseMessage>? responder = null, bool publicUrl = false)
    {
        var harness = new FacebookHarness(responder ?? (_ => FacebookHarness.Ok("""{"id":"video-77"}""")));
        harness.Storage.PublicUrl = publicUrl ? "https://cdn.example.com/signed/clip" : null;
        harness.Storage.Add("vid-1", "video/mp4", Clip);
        harness.Storage.Add("img-1", "image/jpeg", [0xFF, 0xD8]);
        return harness;
    }

    private static PublishableContent Video(string key = "idem-1", params (string Key, string Value)[] extra)
        => FacebookHarness.Content("A long video", ["vid-1"], key, [("facebook.format", "video"), .. extra]);

    [Fact]
    public async Task Video_UploadsMultipartToTheVideosEndpoint()
    {
        var harness = Create();

        var result = await harness.Adapter.PublishAsync(Video("idem-1", ("facebook.title", "My title")), Ct);

        Assert.True(result.IsSuccess);
        Assert.Equal("video-77", result.ExternalPostId);
        var request = Assert.Single(harness.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("/v27.0/100000000000001/videos", request.Uri!.AbsolutePath);
        Assert.Equal(string.Empty, request.Uri.Query);
        Assert.Equal("Bearer " + FacebookHarness.Token, request.Header("Authorization"));
        Assert.DoesNotContain(FacebookHarness.Token, Encoding.Latin1.GetString(request.BodyBytes));

        var parts = ParseMultipart(request);
        var file = Assert.Single(parts, part => part.Name == "source");
        Assert.Equal(Clip, file.Content);
        Assert.Equal("video/mp4", file.ContentType);
        Assert.Equal("true", Field(parts, "published"));
        Assert.Equal("A long video", Field(parts, "description"));
        Assert.Equal("My title", Field(parts, "title"));
        Assert.DoesNotContain(parts, part => part.Name is "file_url" or "scheduled_publish_time" or "access_token");
    }

    [Fact]
    public async Task Video_ViaFileUrl_SendsTheUrlAsJson_OnlyWhenEnabledAndAvailable()
    {
        var enabled = Create(publicUrl: true);
        enabled.Options.VideoUploadViaFileUrl = true;
        var byDefault = Create(publicUrl: true);
        var noUrl = Create();
        noUrl.Options.VideoUploadViaFileUrl = true;

        Assert.True((await enabled.Adapter.PublishAsync(Video(), Ct)).IsSuccess);
        await byDefault.Adapter.PublishAsync(Video(), Ct);
        await noUrl.Adapter.PublishAsync(Video(), Ct);

        var json = FacebookHarness.Json(Assert.Single(enabled.Requests));
        Assert.Equal("https://cdn.example.com/signed/clip", json.GetProperty("file_url").GetString());
        Assert.Equal("A long video", json.GetProperty("description").GetString());
        Assert.Equal(FacebookHarness.Token, json.GetProperty("access_token").GetString());
        Assert.Equal(0, enabled.Storage.OpenReadCount);
        Assert.Contains(ParseMultipart(Assert.Single(byDefault.Requests)), part => part.Name == "source");
        Assert.Contains(ParseMultipart(Assert.Single(noUrl.Requests)), part => part.Name == "source");
    }

    [Fact]
    public async Task Video_UnpublishedAndScheduled_SendPublishedFalseAndTheUnixTime()
    {
        var harness = Create();
        var at = new DateTimeOffset(2099, 5, 1, 12, 30, 0, TimeSpan.Zero);

        await harness.Adapter.PublishAsync(Video("idem-1", ("facebook.publish_mode", "unpublished")), Ct);
        await harness.Adapter.PublishAsync(Video("idem-2", ("facebook.scheduled_publish_at", at.ToString("O"))), Ct);

        var unpublished = ParseMultipart(harness.Requests[0]);
        Assert.Equal("false", Field(unpublished, "published"));
        Assert.DoesNotContain(unpublished, part => part.Name == "scheduled_publish_time");
        var scheduled = ParseMultipart(harness.Requests[1]);
        Assert.Equal("false", Field(scheduled, "published"));
        Assert.Equal(at.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture), Field(scheduled, "scheduled_publish_time"));
    }

    [Fact]
    public async Task Video_RequiresExactlyOneVideoAsset()
    {
        var harness = Create();

        var image = await harness.Adapter.PublishAsync(
            FacebookHarness.Content("x", ["img-1"], "idem-1", ("facebook.format", "video")), Ct);
        var two = await harness.Adapter.PublishAsync(
            FacebookHarness.Content("x", ["vid-1", "vid-1"], "idem-2", ("facebook.format", "video")), Ct);
        var none = await harness.Adapter.PublishAsync(
            FacebookHarness.Content("x", [], "idem-3", ("facebook.format", "video")), Ct);

        Assert.Equal("invalid_asset", image.ErrorCode);
        Assert.Equal("invalid_asset", two.ErrorCode);
        Assert.Equal("invalid_asset", none.ErrorCode);
        Assert.Empty(harness.Requests);
    }

    [Fact]
    public async Task Video_TooLarge_FailsBeforeOpening_AndAtTheCapIsUploaded()
    {
        var tooLarge = Create();
        tooLarge.Options.MaxVideoUploadBytes = Clip.Length - 1;
        var atCap = Create();
        atCap.Options.MaxVideoUploadBytes = Clip.Length;

        var failed = await tooLarge.Adapter.PublishAsync(Video(), Ct);

        Assert.Equal("asset_too_large", failed.ErrorCode);
        Assert.False(failed.Retryable);
        Assert.Empty(tooLarge.Requests);
        Assert.Equal(0, tooLarge.Storage.OpenReadCount);
        Assert.True((await atCap.Adapter.PublishAsync(Video(), Ct)).IsSuccess);
    }

    [Fact]
    public async Task Video_AiLabelAndBrandedContent_FailInsteadOfBeingDropped()
    {
        var harness = Create();

        var ai = await harness.Adapter.PublishAsync(Video("idem-1", ("facebook.is_ai_generated", "true")), Ct);
        var sponsor = await harness.Adapter.PublishAsync(Video("idem-2", ("facebook.branded_sponsor_id", "123")), Ct);

        Assert.Equal("facebook_ai_label_not_supported", ai.ErrorCode);
        Assert.Equal("facebook_branded_content_not_supported", sponsor.ErrorCode);
        Assert.Empty(harness.Requests);
    }

    [Fact]
    public async Task Video_ResponseWithoutAnId_TimeoutAndGraphErrors_AreMapped()
    {
        var noId = await Create(_ => FacebookHarness.Ok("{}")).Adapter.PublishAsync(Video(), Ct);
        var timeout = await Create(_ => throw new TaskCanceledException("slow")).Adapter.PublishAsync(Video(), Ct);
        var token = FacebookHarness.Token;
        var error = await Create(_ => HttpResponses.Json(
            HttpStatusCode.BadRequest,
            $$$"""{"error":{"message":"Bad token {{{token}}}","type":"OAuthException","code":190,"fbtrace_id":"abc"}}""")).Adapter.PublishAsync(Video(), Ct);

        Assert.Equal("invalid_publish_response", noId.ErrorCode);
        Assert.False(noId.Retryable);
        Assert.Equal("facebook_outcome_unknown", timeout.ErrorCode);
        Assert.False(timeout.Retryable);
        Assert.Equal("facebook_token_invalid", error.ErrorCode);
        Assert.DoesNotContain(token, error.ErrorDescription);
    }

    [Fact]
    public async Task Video_IsAcceptedByTheFormatValidator_AndTextWithMediaStillFails()
    {
        var harness = Create();

        var text = await harness.Adapter.PublishAsync(
            FacebookHarness.Content("x", ["vid-1"], "idem-1", ("facebook.format", "text")), Ct);

        Assert.Equal("media_not_supported", text.ErrorCode);
        Assert.Equal("invalid_facebook_format", (await harness.Adapter.PublishAsync(
            FacebookHarness.Content("x", ["vid-1"], "idem-2", ("facebook.format", "clip")), Ct)).ErrorCode);
    }
}

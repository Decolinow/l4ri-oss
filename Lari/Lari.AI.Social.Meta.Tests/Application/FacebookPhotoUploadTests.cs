using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Lari.AI.Social.Domain;
using Lari.AI.Social.Meta.Configuration;
using Lari.AI.Social.Meta.Ports;
using Lari.AI.Testing.Http;
using Xunit;

namespace Lari.AI.Social.Meta.Tests.Application;

/// <summary>
/// Binary (multipart) photo upload. The part name <c>source</c>, the bearer header for multipart, Meta's real
/// size limit and the response shape are to be confirmed in the live run; these tests pin what the adapter sends.
/// </summary>
public sealed class FacebookPhotoUploadTests
{
    private static readonly byte[] Image = [0xFF, 0xD8, 0xFF, 0x00, 0x0D, 0x0A, 0x2D, 0x2D, 0x42];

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
        var harness = new FacebookHarness(responder ?? (_ => FacebookHarness.Ok("""{"id":"photo-9","post_id":"page-1_300"}""")));
        harness.Storage.PublicUrl = publicUrl ? "https://cdn.example.com/signed/asset" : null;
        harness.Storage.Add("img-1", "image/jpeg", Image);
        return harness;
    }

    private static PublishableContent Photo(string key = "idem-1", params (string Key, string Value)[] extra)
        => FacebookHarness.Content("A photo", ["img-1"], key, [("facebook.format", "photo"), .. extra]);

    [Fact]
    public async Task Photo_WithoutPublicUrl_UploadsMultipart()
    {
        var harness = Create();

        var result = await harness.Adapter.PublishAsync(Photo(), Ct);

        Assert.True(result.IsSuccess);
        Assert.Equal("page-1_300", result.ExternalPostId);
        var request = Assert.Single(harness.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("/v27.0/100000000000001/photos", request.Uri!.AbsolutePath);
        Assert.Equal(string.Empty, request.Uri.Query);
        Assert.Equal("Bearer " + FacebookHarness.Token, request.Header("Authorization"));
        Assert.DoesNotContain(FacebookHarness.Token, request.Uri.ToString());
        Assert.DoesNotContain(FacebookHarness.Token, Encoding.Latin1.GetString(request.BodyBytes));

        var parts = ParseMultipart(request);
        var file = Assert.Single(parts, part => part.Name == "source");
        Assert.Equal(Image, file.Content);
        Assert.Equal("image/jpeg", file.ContentType);
        Assert.NotNull(file.FileName);
        Assert.Equal("true", Field(parts, "published"));
        Assert.Equal("A photo", Field(parts, "caption"));
        Assert.DoesNotContain(parts, part => part.Name is "url" or "scheduled_publish_time" or "access_token");
    }

    [Fact]
    public async Task Photo_Binary_UsesTheIdWhenThereIsNoPostId()
    {
        var harness = Create(_ => FacebookHarness.Ok("""{"id":"photo-9"}"""));

        var result = await harness.Adapter.PublishAsync(Photo(), Ct);

        Assert.Equal("photo-9", result.ExternalPostId);
    }

    [Fact]
    public async Task Photo_WithPublicUrl_StillSendsTheUrlBody()
    {
        var harness = Create(publicUrl: true);

        var result = await harness.Adapter.PublishAsync(Photo(), Ct);

        Assert.True(result.IsSuccess);
        var request = Assert.Single(harness.Requests);
        Assert.StartsWith("application/json", request.Header("Content-Type"), StringComparison.Ordinal);
        var body = FacebookHarness.Json(request);
        Assert.Equal("https://cdn.example.com/signed/asset", body.GetProperty("url").GetString());
        Assert.True(body.GetProperty("published").GetBoolean());
        Assert.Equal(FacebookHarness.Token, body.GetProperty("access_token").GetString());
        Assert.Equal(0, harness.Storage.OpenReadCount);
    }

    [Fact]
    public async Task Photo_UrlMode_WithoutUrl_Fails()
    {
        var harness = Create();
        harness.Options.PhotoUploadMode = FacebookPhotoUploadMode.Url;

        var result = await harness.Adapter.PublishAsync(Photo(), Ct);

        Assert.Equal("public_url_unsupported", result.ErrorCode);
        Assert.Empty(harness.Requests);
        Assert.Equal(0, harness.Storage.OpenReadCount);
    }

    [Fact]
    public async Task Photo_BinaryMode_PrefersTheUpload()
    {
        var harness = Create(publicUrl: true);
        harness.Options.PhotoUploadMode = FacebookPhotoUploadMode.Binary;

        var result = await harness.Adapter.PublishAsync(Photo(), Ct);

        Assert.True(result.IsSuccess);
        var parts = ParseMultipart(Assert.Single(harness.Requests));
        Assert.Contains(parts, part => part.Name == "source");
        Assert.DoesNotContain(parts, part => part.Name == "url");
    }

    [Fact]
    public async Task Photo_TooLarge_FailsBeforeOpening()
    {
        var harness = Create();
        harness.Options.MaxPhotoUploadBytes = Image.Length - 1;

        var result = await harness.Adapter.PublishAsync(Photo(), Ct);

        Assert.Equal("asset_too_large", result.ErrorCode);
        Assert.False(result.Retryable);
        Assert.Empty(harness.Requests);
        Assert.Equal(0, harness.Storage.OpenReadCount);
    }

    [Fact]
    public async Task Photo_AtTheCap_IsUploaded()
    {
        var harness = Create();
        harness.Options.MaxPhotoUploadBytes = Image.Length;

        var result = await harness.Adapter.PublishAsync(Photo(), Ct);

        Assert.True(result.IsSuccess);
    }

    [Fact]
    public async Task Photo_Binary_ObjectGoneAtOpen_FailsAsAssetNotFound()
    {
        var harness = Create();
        var media = new FacebookMedia("img-1", "image/jpeg", Image.Length, null, _ => Task.FromResult<Stream?>(null));

        var result = await harness.Client.PublishAsync(Photo(), "idem-1", media, Ct);

        Assert.Equal("asset_not_found", result.ErrorCode);
        Assert.Empty(harness.Requests);
    }

    [Fact]
    public async Task Photo_Binary_Unpublished_And_Scheduled()
    {
        var harness = Create();
        var at = new DateTimeOffset(2099, 5, 1, 12, 30, 0, TimeSpan.Zero);

        await harness.Adapter.PublishAsync(Photo("idem-1", ("facebook.publish_mode", "unpublished")), Ct);
        await harness.Adapter.PublishAsync(
            Photo("idem-2", ("facebook.scheduled_publish_at", at.ToString("O"))), Ct);

        var unpublished = ParseMultipart(harness.Requests[0]);
        Assert.Equal("false", Field(unpublished, "published"));
        Assert.DoesNotContain(unpublished, part => part.Name == "scheduled_publish_time");
        var scheduled = ParseMultipart(harness.Requests[1]);
        Assert.Equal("false", Field(scheduled, "published"));
        Assert.Equal(at.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture), Field(scheduled, "scheduled_publish_time"));
    }

    [Fact]
    public async Task Photo_Binary_WithoutACaption_SendsNoCaptionField()
    {
        var harness = Create();

        await harness.Adapter.PublishAsync(
            FacebookHarness.Content("", ["img-1"], "idem-1", ("facebook.format", "photo")), Ct);

        Assert.DoesNotContain(ParseMultipart(Assert.Single(harness.Requests)), part => part.Name == "caption");
    }

    [Fact]
    public async Task Photo_Binary_Timeout_IsOutcomeUnknown()
    {
        var harness = Create(_ => throw new TaskCanceledException("slow"));

        var result = await harness.Adapter.PublishAsync(Photo(), Ct);

        Assert.Equal("facebook_outcome_unknown", result.ErrorCode);
        Assert.False(result.Retryable);
    }

    [Fact]
    public async Task Photo_Binary_ErrorsAreRedacted_AndMapped()
    {
        var token = FacebookHarness.Token;
        var harness = Create(_ => HttpResponses.Json(
            HttpStatusCode.BadRequest,
            $$$"""{"error":{"message":"Bad token {{{token}}}","type":"OAuthException","code":190,"fbtrace_id":"abc"}}"""));

        var result = await harness.Adapter.PublishAsync(Photo(), Ct);

        Assert.Equal("facebook_token_invalid", result.ErrorCode);
        Assert.DoesNotContain(token, result.ErrorDescription);
    }

    [Fact]
    public async Task Photo_Binary_DisposesTheStream_OnEveryPath()
    {
        var success = Create();
        await success.Adapter.PublishAsync(Photo(), Ct);
        var failure = Create(_ => HttpResponses.Json(HttpStatusCode.BadRequest, """{"error":{"code":100,"message":"x"}}"""));
        await failure.Adapter.PublishAsync(Photo(), Ct);
        var timeout = Create(_ => throw new TaskCanceledException("slow"));
        await timeout.Adapter.PublishAsync(Photo(), Ct);
        using var cancellation = new CancellationTokenSource();
        var cancelled = Create(_ =>
        {
            cancellation.Cancel();
            throw new OperationCanceledException(cancellation.Token);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => cancelled.Adapter.PublishAsync(Photo(), cancellation.Token));

        foreach (var harness in new[] { success, failure, timeout, cancelled })
        {
            var stream = Assert.Single(harness.Storage.OpenedStreams);
            Assert.False(stream.CanRead);
        }
    }
}

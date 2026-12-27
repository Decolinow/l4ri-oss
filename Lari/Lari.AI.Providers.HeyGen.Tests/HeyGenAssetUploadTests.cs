using System.Text.Json;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Providers.HeyGen.Configuration;
using Lari.AI.Testing.Http;
using Xunit;
using static Lari.AI.Providers.HeyGen.Tests.HeyGenTestSupport;

namespace Lari.AI.Providers.HeyGen.Tests;

public sealed class HeyGenAssetUploadTests
{
    private const int Mebibyte = 1024 * 1024;

    [Fact]
    public async Task ImageBytesAreUploadedAndReferencedByAssetId()
    {
        var handler = Handler();
        var request = new TalkingAvatarGenerationRequest(
            Image: [1, 2, 3], ImageContentType: "image/png", AudioUri: SignedAudio);

        await Client(handler).SubmitAsync(request, "k", TestContext.Current.CancellationToken);

        Assert.Equal(2, handler.Requests.Count);
        var upload = handler.Requests[0];
        Assert.Equal(HttpMethod.Post, upload.Method);
        Assert.Equal("/v3/assets", upload.Uri!.AbsolutePath);
        Assert.Equal("secret", upload.Header("x-api-key"));
        Assert.StartsWith("multipart/form-data", upload.Header("Content-Type"));
        Assert.Contains("name=file", upload.Body.Replace("\"", string.Empty));
        var body = JsonDocument.Parse(handler.Requests[1].Body).RootElement;
        Assert.Equal("asset_id", body.GetProperty("image").GetProperty("type").GetString());
        Assert.Equal("asset-1", body.GetProperty("image").GetProperty("asset_id").GetString());
        Assert.Equal(SignedAudio, body.GetProperty("audio_url").GetString());
    }

    [Fact]
    public async Task TheUploadCarriesAKeyDerivedFromTheRequestKeyAndNoKeyWithoutOne()
    {
        var withKey = Handler();
        var withoutKey = Handler();
        var request = new TalkingAvatarGenerationRequest(
            Image: [1, 2, 3], ImageContentType: "image/png", AudioUri: SignedAudio);

        await Client(withKey).SubmitAsync(request, "attempt-1", TestContext.Current.CancellationToken);
        await Client(withoutKey).SubmitAsync(request, null, TestContext.Current.CancellationToken);

        Assert.Equal("attempt-1:upload-image", withKey.Requests[0].Header("Idempotency-Key"));
        Assert.Equal("attempt-1", withKey.Requests[1].Header("Idempotency-Key"));
        Assert.Null(withoutKey.Requests[0].Header("Idempotency-Key"));
    }

    [Fact]
    public async Task AudioBytesAreUploadedAndSentAsAudioAssetId()
    {
        var handler = Handler();
        var request = new TalkingAvatarGenerationRequest(
            ImageUri: SignedImage, Audio: [1, 2, 3], AudioContentType: "audio/mpeg");

        await Client(handler).SubmitAsync(request, "k", TestContext.Current.CancellationToken);

        Assert.Equal("/v3/assets", handler.Requests[0].Uri!.AbsolutePath);
        var body = JsonDocument.Parse(handler.Requests[1].Body).RootElement;
        Assert.Equal("asset-1", body.GetProperty("audio_asset_id").GetString());
        Assert.False(body.TryGetProperty("audio_url", out _));
    }

    [Fact]
    public async Task AnImageOver32MegabytesIsRefusedLocally()
    {
        var handler = Handler();
        var request = new TalkingAvatarGenerationRequest(
            Image: new byte[33 * Mebibyte], ImageContentType: "image/png", AudioUri: SignedAudio);

        await Assert.ThrowsAsync<ArgumentException>(
            () => Client(handler).SubmitAsync(request, "k", TestContext.Current.CancellationToken));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task AnAssetOver50MegabytesIsRefusedLocally()
    {
        var handler = Handler();
        var request = new TalkingAvatarGenerationRequest(
            ImageUri: SignedImage, Audio: new byte[51 * Mebibyte], AudioContentType: "audio/mpeg");

        await Assert.ThrowsAsync<ArgumentException>(
            () => Client(handler).SubmitAsync(request, "k", TestContext.Current.CancellationToken));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task AUrlSourceIsNeverUploaded()
    {
        var handler = Handler();

        await Client(handler).SubmitAsync(UrlAudioRequest(), "k", TestContext.Current.CancellationToken);

        Assert.DoesNotContain(handler.Requests, r => r.Uri!.AbsolutePath == "/v3/assets");
    }

    [Fact]
    public async Task BytesAreRefusedWhenUploadsAreDisabled()
    {
        var handler = Handler();
        var client = Client(handler, Options(o => o.PreferAssetUpload = false));
        var request = new TalkingAvatarGenerationRequest(
            Image: [1, 2, 3], ImageContentType: "image/png", AudioUri: SignedAudio);

        await Assert.ThrowsAsync<NotSupportedException>(
            () => client.SubmitAsync(request, "k", TestContext.Current.CancellationToken));
        Assert.Empty(handler.Requests);
    }
}

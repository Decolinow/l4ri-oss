using Lari.AI.Providers.VoiceStudio.Configuration;
using Lari.AI.Testing.Http;
using Xunit;

namespace Lari.AI.Providers.VoiceStudio.Tests;

public sealed class VoiceStudioTransportTests
{
    [Fact]
    public void CreateRequest_JoinsTheBaseUrlAndPathWithoutDoubleSlashes()
    {
        var transport = Support.Transport(
            new VoiceStudioOptions { BaseUrl = "http://localhost:3900/api/" }, Support.AudioHandler());

        using var request = transport.CreateRequest(HttpMethod.Get, "/profiles");

        Assert.Equal("http://localhost:3900/api/profiles", request.RequestUri!.ToString());
        Assert.Null(request.Headers.Authorization);
    }

    [Fact]
    public void CreateRequest_AddsTheBearerHeaderOnlyWithAnApiKey()
    {
        var keyed = Support.Transport(new VoiceStudioOptions { ApiKey = "abc" }, Support.AudioHandler());
        var blank = Support.Transport(new VoiceStudioOptions { ApiKey = "  " }, Support.AudioHandler());

        using var withKey = keyed.CreateRequest(HttpMethod.Get, "profiles");
        using var withoutKey = blank.CreateRequest(HttpMethod.Get, "profiles");

        Assert.Equal("Bearer", withKey.Headers.Authorization!.Scheme);
        Assert.Equal("abc", withKey.Headers.Authorization.Parameter);
        Assert.Null(withoutKey.Headers.Authorization);
    }

    [Fact]
    public async Task SendAudio_InfersTheContentTypeFromTheConfiguredFormatWhenMissing()
    {
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(Support.Audio)
        });
        var transport = Support.Transport(new VoiceStudioOptions { OutputFormat = "opus" }, handler);

        using var request = transport.CreateRequest(HttpMethod.Get, "x");
        var (content, contentType) = await transport.SendAudioAsync(request, CancellationToken.None);

        Assert.Equal(Support.Audio, content);
        Assert.Equal("audio/ogg", contentType);
    }

    [Fact]
    public async Task SendAudio_AcceptsAnyAudioContentTypeAndKeepsIt()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Bytes(Support.Audio, "audio/x-custom"));
        var transport = Support.Transport(new VoiceStudioOptions(), handler);

        using var request = transport.CreateRequest(HttpMethod.Get, "x");
        var (_, contentType) = await transport.SendAudioAsync(request, CancellationToken.None);

        Assert.Equal("audio/x-custom", contentType);
    }
}

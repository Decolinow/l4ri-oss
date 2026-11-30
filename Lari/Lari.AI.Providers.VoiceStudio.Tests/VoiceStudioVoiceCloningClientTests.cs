using System.Net;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Providers.VoiceStudio.Exceptions;
using Lari.AI.Testing.Http;
using Xunit;

namespace Lari.AI.Providers.VoiceStudio.Tests;

public sealed class VoiceStudioVoiceCloningClientTests
{
    private static readonly byte[] Wav = [9, 8, 7, 6];

    [Theory]
    [InlineData("[{\"id\":\"a\",\"name\":\"A\"}]")]
    [InlineData("{\"profiles\":[{\"id\":\"a\",\"name\":\"A\"}]}")]
    [InlineData("{\"items\":[{\"voice_id\":\"a\",\"name\":\"A\"}]}")]
    public async Task ListProfiles_AcceptsTheDocumentedShapes(string json)
    {
        var handler = Support.JsonHandler(json);

        var profiles = await Support.Cloning(handler).ListProfilesAsync();

        var profile = Assert.Single(profiles);
        Assert.Equal("a", profile.VoiceProfileId);
        Assert.Equal("A", profile.Name);
        Assert.Equal("clone", profile.Kind);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("http://localhost:3900/profiles", request.Uri!.ToString());
    }

    [Fact]
    public async Task ListProfiles_SkipsEntriesWithoutAnIdAndMapsOptionalFields()
    {
        var handler = Support.JsonHandler(
            "[{\"name\":\"no id\"},{\"id\":\"b\",\"kind\":\"design\",\"language\":\"en\",\"ref_text\":\"hi\",\"instruct\":\"warm\",\"engine\":\"e1\"}]");

        var profiles = await Support.Cloning(handler).ListProfilesAsync();

        var profile = Assert.Single(profiles);
        Assert.Equal("b", profile.VoiceProfileId);
        Assert.Equal("b", profile.Name);
        Assert.Equal("design", profile.Kind);
        Assert.Equal("en", profile.Language);
        Assert.Equal("hi", profile.ReferenceText);
        Assert.Equal("warm", profile.Instructions);
        Assert.Equal("e1", profile.ModelId);
    }

    [Theory]
    [InlineData("{\"other\":1}")]
    [InlineData("\"text\"")]
    [InlineData("{\"profiles\":{}}")]
    public async Task ListProfiles_AnyOtherShape_Throws(string json)
        => await Assert.ThrowsAsync<VoiceStudioException>(() => Support.Cloning(Support.JsonHandler(json)).ListProfilesAsync());

    [Fact]
    public async Task ListProfiles_InvalidJson_Throws()
        => await Assert.ThrowsAsync<VoiceStudioException>(() => Support.Cloning(Support.JsonHandler("not json")).ListProfilesAsync());

    [Fact]
    public async Task ListProfiles_AboveTheOneMiBProfileLimit_Throws()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Bytes(new byte[(1024 * 1024) + 1], "application/json"));

        await Assert.ThrowsAsync<VoiceStudioException>(() => Support.Cloning(handler).ListProfilesAsync());
    }

    [Fact]
    public async Task GetReferenceAudio_EscapesTheIdIntoOneSegmentAndReturnsAudio()
    {
        var handler = Support.AudioHandler();

        var audio = await Support.Cloning(handler).GetReferenceAudioAsync(" a/b?c ");

        var request = Assert.Single(handler.Requests);
        Assert.Equal("http://localhost:3900/profiles/a%2Fb%3Fc/audio", request.Uri!.OriginalString);
        Assert.Equal(string.Empty, request.Uri.Query);
        Assert.Equal(Support.Audio, audio.Content);
        Assert.Equal("audio/mpeg", audio.ContentType);
    }

    [Fact]
    public async Task GetReferenceAudio_BlankId_Throws()
        => await Assert.ThrowsAsync<ArgumentException>(() => Support.Cloning(Support.AudioHandler()).GetReferenceAudioAsync(" "));

    [Fact]
    public async Task GetReferenceAudio_ResponseAboveTheLimit_Throws()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Bytes(new byte[10], "audio/wav"));

        await Assert.ThrowsAsync<VoiceStudioException>(
            () => Support.Cloning(handler, o => o.MaxResponseBytes = 5).GetReferenceAudioAsync("a"));
    }

    [Fact]
    public async Task Clone_SendsTheMultipartFieldsAndSanitizesTheFileName()
    {
        var handler = Support.JsonHandler("{\"id\":\"new-1\",\"name\":\"Server name\"}");

        var result = await Support.Cloning(handler, o => o.ApiKey = "k").CloneAsync(new VoiceCloningRequest(
            " Narrator ", Wav, "audio/wav", "..\\x.wav", " reference text ", null, " warm ", 42));

        Assert.Equal("new-1", result.VoiceProfileId);
        Assert.Equal("Server name", result.Name);
        Assert.Equal("voicestudio", result.ProviderName);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("http://localhost:3900/profiles", request.Uri!.ToString());
        Assert.Equal("Bearer k", request.Header("Authorization"));
        Assert.StartsWith("multipart/form-data", request.Header("Content-Type"));
        var body = request.Body.Replace("\"", string.Empty);
        Assert.Contains("name=name\r\n\r\nNarrator\r\n", body);
        Assert.Contains("name=kind\r\n\r\nclone\r\n", body);
        Assert.Contains("name=ref_text\r\n\r\nreference text\r\n", body);
        Assert.Contains("name=instruct\r\n\r\nwarm\r\n", body);
        Assert.Contains("name=language\r\n\r\nAuto\r\n", body);
        Assert.Contains("name=seed\r\n\r\n42\r\n", body);
        Assert.Contains("name=ref_audio; filename=x.wav", body);
        Assert.DoesNotContain("..", body.Split("name=ref_audio", 2)[1].Split("\r\n", 2)[0]);
    }

    [Fact]
    public async Task Clone_OmitsTheSeedWhenUnsetAndUsesTheGivenLanguage()
    {
        var handler = Support.JsonHandler("{\"profile_id\":\"p-2\"}");

        var result = await Support.Cloning(handler).CloneAsync(new VoiceCloningRequest(
            "Voice", Wav, "audio/wav", "", Language: "pt"));

        Assert.Equal("p-2", result.VoiceProfileId);
        Assert.Equal("Voice", result.Name);
        var body = handler.Requests[0].Body.Replace("\"", string.Empty);
        Assert.DoesNotContain("name=seed", body);
        Assert.Contains("name=language\r\n\r\npt\r\n", body);
        Assert.Contains("filename=reference-audio.wav", body);
    }

    [Fact]
    public async Task Clone_InvalidInput_ThrowsBeforeAnyRequest()
    {
        var handler = Support.JsonHandler("{\"id\":\"x\"}");
        var client = Support.Cloning(handler, o => o.MaxRequestBytes = 8);

        await Assert.ThrowsAsync<ArgumentException>(() => client.CloneAsync(new VoiceCloningRequest(" ", Wav, "audio/wav", "a.wav")));
        await Assert.ThrowsAsync<ArgumentException>(() => client.CloneAsync(new VoiceCloningRequest("n", [], "audio/wav", "a.wav")));
        await Assert.ThrowsAsync<ArgumentException>(() => client.CloneAsync(new VoiceCloningRequest("n", new byte[9], "audio/wav", "a.wav")));
        await Assert.ThrowsAsync<ArgumentException>(() => client.CloneAsync(new VoiceCloningRequest("n", Wav, "text/plain", "a.wav")));
        await Assert.ThrowsAsync<ArgumentException>(() => client.CloneAsync(new VoiceCloningRequest("n", Wav, "not a type", "a.wav")));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Clone_ResponseWithoutAnId_Throws()
        => await Assert.ThrowsAsync<VoiceStudioException>(
            () => Support.Cloning(Support.JsonHandler("{\"name\":\"x\"}")).CloneAsync(new VoiceCloningRequest("n", Wav, "audio/wav", "a.wav")));

    [Fact]
    public async Task Clone_NonSuccess_MapsTheError()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Json(HttpStatusCode.UnprocessableEntity, "{\"detail\":\"bad audio\"}"));

        var ex = await Assert.ThrowsAsync<VoiceStudioException>(
            () => Support.Cloning(handler).CloneAsync(new VoiceCloningRequest("n", Wav, "audio/wav", "a.wav")));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, ex.StatusCode);
        Assert.Contains("bad audio", ex.Message);
    }

    [Fact]
    public async Task Requests_OutlivingTheTimeoutOrFailingToConnect_ThrowVoiceStudioException()
    {
        var hanging = Support.Cloning(new Support.HangingHandler(), o => o.TimeoutSeconds = 1);
        var ex = await Assert.ThrowsAsync<VoiceStudioException>(() => hanging.ListProfilesAsync());
        Assert.Contains("timed out", ex.Message);

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => hanging.ListProfilesAsync(cts.Token));

        var down = Support.Cloning(new Support.ThrowingHandler(new HttpRequestException("refused")));
        await Assert.ThrowsAsync<VoiceStudioException>(() => down.ListProfilesAsync());
    }
}

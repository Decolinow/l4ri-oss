using Lari.AI.Core.Generation.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Generation;

public sealed class TalkingAvatarContractTests
{
    private static readonly byte[] Bytes = [1, 2, 3];

    [Fact]
    public void ImageBytesAndImageUriTogetherAreRejected()
    {
        var request = new TalkingAvatarGenerationRequest(
            Image: Bytes, ImageContentType: "image/png", ImageUri: "https://cdn.test/a.png",
            AudioUri: "https://cdn.test/a.mp3");

        Assert.NotNull(TalkingAvatarGenerationRequestValidator.Validate(request));
    }

    [Fact]
    public void NoVisualSourceIsRejected()
    {
        var request = new TalkingAvatarGenerationRequest(AudioUri: "https://cdn.test/a.mp3");

        Assert.NotNull(TalkingAvatarGenerationRequestValidator.Validate(request));
    }

    [Fact]
    public void VideoBytesWithAudioUriAreValid()
    {
        var request = new TalkingAvatarGenerationRequest(
            AudioUri: "https://cdn.test/a.mp3", Video: Bytes, VideoContentType: "video/mp4");

        Assert.Null(TalkingAvatarGenerationRequestValidator.Validate(request));
    }

    [Fact]
    public void ImageAndVideoSourcesTogetherAreRejected()
    {
        var request = new TalkingAvatarGenerationRequest(
            Image: Bytes, ImageContentType: "image/png", Video: Bytes, VideoContentType: "video/mp4",
            AudioUri: "https://cdn.test/a.mp3");

        Assert.NotNull(TalkingAvatarGenerationRequestValidator.Validate(request));
    }

    [Fact]
    public void AudioAndScriptTogetherAreRejected()
    {
        var request = new TalkingAvatarGenerationRequest(
            ImageUri: "https://cdn.test/a.png", AudioUri: "https://cdn.test/a.mp3",
            ScriptText: "hello", VoiceProfileId: "v1");

        Assert.NotNull(TalkingAvatarGenerationRequestValidator.Validate(request));
    }

    [Fact]
    public void ScriptWithoutVoiceIsRejected()
    {
        var request = new TalkingAvatarGenerationRequest(ImageUri: "https://cdn.test/a.png", ScriptText: "hello");

        Assert.NotNull(TalkingAvatarGenerationRequestValidator.Validate(request));
    }

    [Fact]
    public void ImageUriWithAudioUriIsValid()
    {
        var request = new TalkingAvatarGenerationRequest(
            ImageUri: "https://cdn.test/a.png", AudioUri: "https://cdn.test/a.mp3");

        Assert.Null(TalkingAvatarGenerationRequestValidator.Validate(request));
    }

    [Fact]
    public void ImageBytesWithScriptAndVoiceIsValid()
    {
        var request = new TalkingAvatarGenerationRequest(
            Image: Bytes, ImageContentType: "image/png", ScriptText: "hello", VoiceProfileId: "v1");

        Assert.Null(TalkingAvatarGenerationRequestValidator.Validate(request));
    }

    [Fact]
    public void ANonHttpsUriIsRejected()
    {
        var request = new TalkingAvatarGenerationRequest(
            ImageUri: "http://cdn.test/a.png", AudioUri: "https://cdn.test/a.mp3");

        Assert.NotNull(TalkingAvatarGenerationRequestValidator.Validate(request));
    }

    [Fact]
    public void BytesWithoutAContentTypeAreRejected()
    {
        var request = new TalkingAvatarGenerationRequest(
            Image: Bytes, Audio: Bytes, AudioContentType: "audio/mpeg");

        Assert.NotNull(TalkingAvatarGenerationRequestValidator.Validate(request));
    }
}

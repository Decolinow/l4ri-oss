using System.Net;
using Lari.AI.Providers.HeyGen.Configuration;
using Lari.AI.Core.Generation.Download;
using Lari.AI.Providers.HeyGen.Download;
using Lari.AI.Testing.Http;
using Xunit;

namespace Lari.AI.Providers.HeyGen.Tests;

public sealed class HeyGenDownloadTests
{
    private static byte[] Mp4() => FixtureFile.ReadBytes("output.mp4");

    private static SafeMediaDownloader Downloader(FakeHttpMessageHandler handler, Action<HeyGenOptions>? configure = null)
    {
        var options = new HeyGenOptions { ApiKey = "secret" };
        configure?.Invoke(options);
        return new SafeMediaDownloader(HeyGenDownloadPolicy.From(options), new HttpClient(handler));
    }

    private static FakeHttpMessageHandler Serving(byte[]? content = null, string contentType = "video/mp4")
        => new(_ => HttpResponses.Bytes(content ?? Mp4(), contentType));

    private static Task<DownloadedMedia> Download(
        SafeMediaDownloader downloader, string uri, MediaKind kind = MediaKind.Video)
        => downloader.DownloadAsync(new Uri(uri), kind, TestContext.Current.CancellationToken);

    [Fact]
    public async Task AnAllowlistedHttpsHostIsDownloadedWithoutCredentials()
    {
        var handler = Serving();

        var media = await Download(Downloader(handler), "https://files.heygen.ai/video/output.mp4");

        Assert.Equal(Mp4(), media.Content);
        Assert.Null(Assert.Single(handler.Requests).Header("x-api-key"));
        Assert.Null(handler.Requests[0].Header("Authorization"));
    }

    [Fact]
    public async Task ADownloadFromAHostOutsideTheAllowlistIsRefusedWithoutARequest()
    {
        var handler = Serving();

        await Assert.ThrowsAsync<InvalidDataException>(
            () => Download(Downloader(handler), "https://cdn.example.test/output.mp4"));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task AnHttpUrlIsRefused()
    {
        var handler = Serving();

        await Assert.ThrowsAsync<InvalidDataException>(
            () => Download(Downloader(handler), "http://files.heygen.ai/output.mp4"));
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("https://evilheygen.ai/output.mp4")]
    [InlineData("https://heygen.ai.evil.test/output.mp4")]
    public async Task AHostThatOnlyContainsTheAllowedNameIsRefused(string uri)
    {
        var handler = Serving();

        await Assert.ThrowsAsync<InvalidDataException>(() => Download(Downloader(handler), uri));
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("https://127.0.0.1/output.mp4")]
    [InlineData("https://[::1]/output.mp4")]
    public async Task AnIpLiteralHostIsRefused(string uri)
    {
        var handler = Serving();

        await Assert.ThrowsAsync<InvalidDataException>(
            () => Download(Downloader(handler, o => o.DownloadHostAllowlist = ["127.0.0.1", "::1", "heygen.ai"]), uri));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task ADeclaredLengthOverTheCapIsRefusedBeforeReading()
    {
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new UnreadableContent(declaredLength: 1000)
        });

        var exception = await Assert.ThrowsAsync<InvalidDataException>(
            () => Download(Downloader(handler, o => o.MaxDownloadBytes = 100), "https://files.heygen.ai/output.mp4"));

        Assert.Contains("maximum download size", exception.Message);
    }

    [Fact]
    public async Task AnUndeclaredLengthOverTheCapIsRefusedWhileReading()
    {
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new UnreadableContent(declaredLength: null, streamedBytes: 1000)
        });

        var exception = await Assert.ThrowsAsync<InvalidDataException>(
            () => Download(Downloader(handler, o => o.MaxDownloadBytes = 100), "https://files.heygen.ai/output.mp4"));

        Assert.Contains("maximum download size", exception.Message);
    }

    [Fact]
    public async Task ARedirectToAnotherHostIsRefused()
    {
        var handler = new FakeHttpMessageHandler(_ => Redirect("https://evil.example.test/output.mp4"));

        await Assert.ThrowsAsync<InvalidDataException>(
            () => Download(Downloader(handler), "https://files.heygen.ai/output.mp4"));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ARedirectWithinTheAllowlistIsFollowedOnce()
    {
        var calls = 0;
        var handler = new FakeHttpMessageHandler(_ => ++calls == 1
            ? Redirect("https://cdn.heygen.ai/moved.mp4")
            : HttpResponses.Bytes(Mp4(), "video/mp4"));

        var media = await Download(Downloader(handler), "https://files.heygen.ai/output.mp4");

        Assert.Equal(Mp4(), media.Content);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task ASecondRedirectIsRefused()
    {
        var handler = new FakeHttpMessageHandler(_ => Redirect("https://cdn.heygen.ai/moved.mp4"));

        await Assert.ThrowsAsync<InvalidDataException>(
            () => Download(Downloader(handler), "https://files.heygen.ai/output.mp4"));
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task AVideoWithoutTheMp4SignatureIsRefused()
    {
        var handler = Serving("<html>not a video at all, just text</html>"u8.ToArray());

        await Assert.ThrowsAsync<InvalidDataException>(
            () => Download(Downloader(handler), "https://files.heygen.ai/output.mp4"));
    }

    [Fact]
    public async Task TheThumbnailAndSubtitleUseTheSameRulesWithSmallerCaps()
    {
        var thumbnail = await Download(
            Downloader(Serving(FixtureFile.ReadBytes("thumb.png"), "image/png")),
            "https://files.heygen.ai/thumb.png", MediaKind.Image);
        var subtitle = await Download(
            Downloader(Serving(FixtureFile.ReadBytes("captions.srt"), "application/x-subrip")),
            "https://files.heygen.ai/captions.srt", MediaKind.Subtitle);
        var plainSubtitle = await Download(
            Downloader(Serving(FixtureFile.ReadBytes("captions.srt"), "text/plain")),
            "https://files.heygen.ai/captions.srt", MediaKind.Subtitle);

        Assert.Equal("image/png", thumbnail.ContentType);
        Assert.Equal("application/x-subrip", subtitle.ContentType);
        // The type comes from the validated text, not from the server header.
        Assert.Equal("application/x-subrip", plainSubtitle.ContentType);

        // The small cap does not depend on MaxDownloadBytes.
        var big = new byte[SafeMediaDownloadPolicy.DefaultMaxAuxiliaryBytes + 1];
        big[0] = 0x89; big[1] = 0x50; big[2] = 0x4e; big[3] = 0x47;
        await Assert.ThrowsAsync<InvalidDataException>(
            () => Download(Downloader(Serving(big, "image/png")), "https://files.heygen.ai/thumb.png", MediaKind.Image));
        await Assert.ThrowsAsync<InvalidDataException>(
            () => Download(Downloader(Serving(FixtureFile.ReadBytes("output.mp4"), "image/png")), "https://files.heygen.ai/thumb.png", MediaKind.Image));
        await Assert.ThrowsAsync<InvalidDataException>(
            () => Download(Downloader(Serving(FixtureFile.ReadBytes("captions.srt"), "video/mp4")), "https://files.heygen.ai/captions.srt", MediaKind.Subtitle));
    }

    private static HttpResponseMessage Redirect(string location)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Redirect);
        response.Headers.Location = new Uri(location);
        return response;
    }

    private sealed class UnreadableContent(long? declaredLength, int streamedBytes = 0) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => stream.WriteAsync(new byte[streamedBytes]).AsTask();

        protected override Task<Stream> CreateContentReadStreamAsync()
            => Task.FromResult<Stream>(new NonSeekableStream(streamedBytes));

        protected override bool TryComputeLength(out long length)
        {
            length = declaredLength ?? 0;
            return declaredLength is not null;
        }
    }

    private sealed class NonSeekableStream(int length) : Stream
    {
        private int _remaining = length;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = Math.Min(count, _remaining);
            Array.Clear(buffer, offset, read);
            _remaining -= read;
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

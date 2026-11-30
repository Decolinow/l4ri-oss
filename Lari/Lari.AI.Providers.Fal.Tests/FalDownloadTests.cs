using System.Net;
using System.Net.Http.Headers;
using Lari.AI.Providers.Fal.Configuration;
using Lari.AI.Core.Generation.Download;
using Lari.AI.Providers.Fal.Download;
using Lari.AI.Testing.Http;
using Xunit;

namespace Lari.AI.Providers.Fal.Tests;

public sealed class FalDownloadTests
{
    private static byte[] Mp4() => FixtureFile.ReadBytes("output.mp4");

    private static SafeMediaDownloader Downloader(FakeHttpMessageHandler handler, Action<FalOptions>? configure = null)
    {
        var options = new FalOptions { ApiKey = "secret" };
        configure?.Invoke(options);
        return new SafeMediaDownloader(FalDownloadPolicy.From(options), new HttpClient(handler));
    }

    private static FakeHttpMessageHandler Serving(byte[]? content = null)
        => new(_ => HttpResponses.Bytes(content ?? Mp4(), "video/mp4"));

    private static Task<DownloadedMedia> Download(SafeMediaDownloader downloader, string uri)
        => downloader.DownloadAsync(new Uri(uri), MediaKind.Video, TestContext.Current.CancellationToken);

    [Fact]
    public async Task AnAllowlistedHttpsHostIsDownloadedWithoutAuthorization()
    {
        var handler = Serving();

        var media = await Download(Downloader(handler), "https://v3.fal.media/files/x/output.mp4");

        Assert.Equal(Mp4(), media.Content);
        Assert.Equal("video/mp4", media.ContentType);
        Assert.Null(Assert.Single(handler.Requests).Header("Authorization"));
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
            () => Download(Downloader(handler), "http://v3.fal.media/output.mp4"));
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("https://evilfal.media/output.mp4")]
    [InlineData("https://fal.media.evil.test/output.mp4")]
    public async Task AHostThatOnlyContainsTheAllowedNameIsRefused(string uri)
    {
        var handler = Serving();

        await Assert.ThrowsAsync<InvalidDataException>(() => Download(Downloader(handler), uri));
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("https://127.0.0.1/output.mp4")]
    [InlineData("https://[::1]/output.mp4")]
    [InlineData("https://10.0.0.5/output.mp4")]
    public async Task AnIpLiteralHostIsRefused(string uri)
    {
        var handler = Serving();

        await Assert.ThrowsAsync<InvalidDataException>(
            () => Download(Downloader(handler, o => o.DownloadHostAllowlist = ["127.0.0.1", "10.0.0.5", "fal.media"]), uri));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task ADeclaredLengthOverTheCapIsRefusedBeforeReading()
    {
        var handler = new FakeHttpMessageHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new UnreadableContent(declaredLength: 1000) };
            return response;
        });

        var exception = await Assert.ThrowsAsync<InvalidDataException>(
            () => Download(Downloader(handler, o => o.MaxDownloadBytes = 100), "https://v3.fal.media/output.mp4"));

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
            () => Download(Downloader(handler, o => o.MaxDownloadBytes = 100), "https://v3.fal.media/output.mp4"));

        Assert.Contains("maximum download size", exception.Message);
    }

    [Fact]
    public async Task ARedirectToAnotherHostIsRefused()
    {
        var handler = new FakeHttpMessageHandler(_ => Redirect("https://evil.example.test/output.mp4"));

        await Assert.ThrowsAsync<InvalidDataException>(
            () => Download(Downloader(handler), "https://v3.fal.media/output.mp4"));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ARedirectWithinTheAllowlistIsFollowedOnce()
    {
        var calls = 0;
        var handler = new FakeHttpMessageHandler(_ => ++calls == 1
            ? Redirect("https://v2.fal.media/moved.mp4")
            : HttpResponses.Bytes(Mp4(), "video/mp4"));

        var media = await Download(Downloader(handler), "https://v3.fal.media/output.mp4");

        Assert.Equal(Mp4(), media.Content);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Null(handler.Requests[1].Header("Authorization"));
    }

    [Fact]
    public async Task ASecondRedirectIsRefused()
    {
        var handler = new FakeHttpMessageHandler(_ => Redirect("https://v2.fal.media/moved.mp4"));

        await Assert.ThrowsAsync<InvalidDataException>(
            () => Download(Downloader(handler), "https://v3.fal.media/output.mp4"));
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task AFileWithoutTheMp4SignatureIsRefused()
    {
        var handler = Serving("<html>not a video at all, just text</html>"u8.ToArray());

        await Assert.ThrowsAsync<InvalidDataException>(
            () => Download(Downloader(handler), "https://v3.fal.media/output.mp4"));
    }

    private static HttpResponseMessage Redirect(string location)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Redirect);
        response.Headers.Location = new Uri(location);
        return response;
    }

    /// <summary>Content whose length is not computed from the data, so a declared length can differ from the stream.</summary>
    private sealed class UnreadableContent(long? declaredLength, int streamedBytes = 0) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
            => stream.WriteAsync(new byte[streamedBytes]).AsTask();

        protected override Stream CreateContentReadStream(CancellationToken cancellationToken)
            => new NonSeekableStream(streamedBytes);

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

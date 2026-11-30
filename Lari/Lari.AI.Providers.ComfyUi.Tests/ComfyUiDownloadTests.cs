using System.Net;
using System.Net.Http.Headers;
using Lari.AI.Providers.ComfyUi.Exceptions;
using Lari.AI.Providers.ComfyUi.Http;
using Lari.AI.Testing.Http;
using Xunit;
using static Lari.AI.Providers.ComfyUi.Tests.ComfyUiTestSupport;

namespace Lari.AI.Providers.ComfyUi.Tests;

public sealed class ComfyUiDownloadTests
{
    private static readonly ComfyUiOutputFile Good = new("ComfyUI_00001_.png", string.Empty, "output");

    private static ComfyUiImageDownloader Downloader(HttpMessageHandler handler, long maxBytes = 1_000_000, Action<Configuration.ComfyUiOptions>? tweak = null)
        => new(Sender(handler, Options(tweak)), maxBytes, TimeSpan.FromSeconds(5));

    private static FakeHttpMessageHandler Serving(byte[] bytes, string contentType = "image/png")
        => new(_ => HttpResponses.Bytes(bytes, contentType));

    [Fact]
    public async Task BuildsTheViewUrlFromTheBaseUrl_AndSendsTheToken()
    {
        var handler = Serving(FixtureFile.ReadBytes("output.png"));

        var image = await Downloader(handler).DownloadAsync(new("a b.png", "sub/dir", "output"), CancellationToken.None);

        var request = Assert.Single(handler.Requests);
        Assert.Equal("http://127.0.0.1:8188/view?filename=a%20b.png&subfolder=sub%2Fdir&type=output", request.Uri!.AbsoluteUri);
        Assert.Equal($"Bearer {Token}", request.Header("Authorization"));
        Assert.Equal("image/png", image.ContentType);
        Assert.Equal(FixtureFile.ReadBytes("output.png"), image.Content);
    }

    [Fact]
    public async Task KeepsABaseUrlPathPrefix()
    {
        var handler = Serving(FixtureFile.ReadBytes("output.png"));

        await Downloader(handler, tweak: o => o.BaseUrl = "https://comfy.example.test/api").DownloadAsync(Good, CancellationToken.None);

        Assert.Equal("https://comfy.example.test/api/view?filename=ComfyUI_00001_.png&subfolder=&type=output",
            Assert.Single(handler.Requests).Uri!.AbsoluteUri);
    }

    [Theory]
    [InlineData("../secret.png", "", "output")]
    [InlineData("..", "", "output")]
    [InlineData("a/b.png", "", "output")]
    [InlineData("a\\b.png", "", "output")]
    [InlineData("C:evil.png", "", "output")]
    [InlineData("a..b.png", "", "output")]
    [InlineData("", "", "output")]
    [InlineData("x.png", "../up", "output")]
    [InlineData("x.png", "a/../b", "output")]
    [InlineData("x.png", "/abs", "output")]
    [InlineData("x.png", "a\\b", "output")]
    [InlineData("x.png", "a//b", "output")]
    [InlineData("x.png", "C:", "output")]
    [InlineData("x.png", "", "temp")]
    [InlineData("x.png", "", "input")]
    [InlineData("x.png", "", "")]
    [InlineData("x.png", "", "OUTPUT")]
    public async Task RefusesUnsafeReferences_BeforeAnyRequest(string filename, string subfolder, string type)
    {
        var handler = Serving(FixtureFile.ReadBytes("output.png"));

        var failure = await Assert.ThrowsAsync<ComfyUiException>(
            () => Downloader(handler).DownloadAsync(new(filename, subfolder, type), CancellationToken.None));

        Assert.Equal(ComfyUiErrorCategory.InvalidOutput, failure.Category);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task AcceptsASubfolderAndOtherImageSignatures()
    {
        var jpeg = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0, 0x10, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0, 1 };
        var webp = "RIFF\0\0\0\0WEBPVP8 "u8.ToArray();

        var jpegImage = await Downloader(Serving(jpeg, "text/html")).DownloadAsync(new("x.jpg", "2026-11", "output"), CancellationToken.None);
        var webpImage = await Downloader(Serving(webp, "application/octet-stream")).DownloadAsync(Good, CancellationToken.None);

        Assert.Equal("image/jpeg", jpegImage.ContentType);
        Assert.Equal("image/webp", webpImage.ContentType);
    }

    [Fact]
    public async Task NeverFollowsARedirect()
    {
        var handler = new FakeHttpMessageHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.Location = new Uri("http://169.254.169.254/latest/meta-data");
            return response;
        });

        var failure = await Assert.ThrowsAsync<ComfyUiException>(() => Downloader(handler).DownloadAsync(Good, CancellationToken.None));

        Assert.Equal(ComfyUiErrorCategory.RedirectRefused, failure.Category);
        Assert.False(failure.IsTransient);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task RefusesAFileThatIsNotAnImage()
    {
        var html = Serving("<html>login</html> padding padding"u8.ToArray(), "image/png");
        var tiny = Serving([0x89, 0x50], "image/png");

        var notImage = await Assert.ThrowsAsync<ComfyUiException>(() => Downloader(html).DownloadAsync(Good, CancellationToken.None));
        var tooShort = await Assert.ThrowsAsync<ComfyUiException>(() => Downloader(tiny).DownloadAsync(Good, CancellationToken.None));

        Assert.Equal(ComfyUiErrorCategory.InvalidOutput, notImage.Category);
        Assert.Equal(ComfyUiErrorCategory.InvalidOutput, tooShort.Category);
    }

    [Fact]
    public async Task RefusesADeclaredOversizeBody()
    {
        var png = FixtureFile.ReadBytes("output.png");
        var handler = Serving(png);

        var failure = await Assert.ThrowsAsync<ComfyUiException>(
            () => Downloader(handler, maxBytes: png.Length - 1).DownloadAsync(Good, CancellationToken.None));

        Assert.Equal(ComfyUiErrorCategory.InvalidOutput, failure.Category);
        Assert.Contains("maximum download size", failure.Message);
    }

    [Fact]
    public async Task RefusesAnOversizeBodyWithoutADeclaredLength()
    {
        var png = FixtureFile.ReadBytes("output.png");
        var handler = new FakeHttpMessageHandler(_ =>
        {
            var content = new StreamContent(new UnknownLengthStream(png));
            content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });

        var failure = await Assert.ThrowsAsync<ComfyUiException>(
            () => Downloader(handler, maxBytes: png.Length - 1).DownloadAsync(Good, CancellationToken.None));
        Assert.Contains("maximum download size", failure.Message);

        var ok = await Downloader(handler, maxBytes: png.Length).DownloadAsync(Good, CancellationToken.None);
        Assert.Equal(png.Length, ok.Content.Length);
    }

    [Fact]
    public async Task MapsMissingFileAndAuthFailures()
    {
        var missing = new FakeHttpMessageHandler(_ => HttpResponses.Status(HttpStatusCode.NotFound));
        var denied = new FakeHttpMessageHandler(_ => HttpResponses.Status(HttpStatusCode.Forbidden));

        Assert.Equal(ComfyUiErrorCategory.NotFound,
            (await Assert.ThrowsAsync<ComfyUiException>(() => Downloader(missing).DownloadAsync(Good, CancellationToken.None))).Category);
        Assert.Equal(ComfyUiErrorCategory.Unauthorized,
            (await Assert.ThrowsAsync<ComfyUiException>(() => Downloader(denied).DownloadAsync(Good, CancellationToken.None))).Category);
    }

    /// <summary>A stream that hides its length, like a chunked response.</summary>
    private sealed class UnknownLengthStream(byte[] data) : Stream
    {
        private readonly MemoryStream _inner = new(data);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

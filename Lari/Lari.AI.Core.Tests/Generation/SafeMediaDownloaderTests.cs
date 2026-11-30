using System.Net;
using Lari.AI.Core.Generation.Download;
using Xunit;

namespace Lari.AI.Core.Tests.Generation;

public sealed class SafeMediaDownloaderTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(respond(request));
        }
    }

    private static byte[] Mp4() => [0, 0, 0, 24, (byte)'f', (byte)'t', (byte)'y', (byte)'p', 1, 2, 3, 4, 5, 6];

    private static HttpResponseMessage Bytes(byte[] content, string type = "video/mp4")
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };
        response.Content.Headers.ContentType = new(type);
        return response;
    }

    private static HttpResponseMessage Redirect(string location)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Found);
        response.Headers.Location = new Uri(location);
        return response;
    }

    private static SafeMediaDownloader Create(StubHandler handler, long max = 1000)
        => new(new SafeMediaDownloadPolicy("test", ["media.example"], max), new HttpClient(handler));

    [Fact]
    public async Task DownloadsAllowlistedHostAndSubdomainWithoutCredentials()
    {
        var handler = new StubHandler(_ => Bytes(Mp4()));
        var media = await Create(handler).DownloadAsync(new Uri("https://cdn.media.example/a.mp4"), MediaKind.Video, TestContext.Current.CancellationToken);

        Assert.Equal("video/mp4", media.ContentType);
        Assert.Equal(Mp4(), media.Content);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("http://media.example/a.mp4")]
    [InlineData("https://evil.example/a.mp4")]
    [InlineData("https://notmedia.example/a.mp4")]
    [InlineData("https://127.0.0.1/a.mp4")]
    [InlineData("https://[::1]/a.mp4")]
    public async Task RejectsDisallowedUris(string uri)
    {
        var handler = new StubHandler(_ => Bytes(Mp4()));
        await Assert.ThrowsAsync<InvalidDataException>(
            () => Create(handler).DownloadAsync(new Uri(uri), MediaKind.Video, TestContext.Current.CancellationToken));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task FollowsOneAllowedRedirectOnly()
    {
        var calls = 0;
        var once = new StubHandler(_ => ++calls == 1 ? Redirect("https://b.media.example/x.mp4") : Bytes(Mp4()));
        await Create(once).DownloadAsync(new Uri("https://media.example/a.mp4"), MediaKind.Video, TestContext.Current.CancellationToken);

        var twice = new StubHandler(_ => Redirect("https://b.media.example/x.mp4"));
        await Assert.ThrowsAsync<InvalidDataException>(
            () => Create(twice).DownloadAsync(new Uri("https://media.example/a.mp4"), MediaKind.Video, TestContext.Current.CancellationToken));

        var offList = new StubHandler(_ => Redirect("https://evil.example/x.mp4"));
        await Assert.ThrowsAsync<InvalidDataException>(
            () => Create(offList).DownloadAsync(new Uri("https://media.example/a.mp4"), MediaKind.Video, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task EnforcesSizeCapOnDeclaredAndStreamedLength()
    {
        var handler = new StubHandler(_ => Bytes(new byte[2000]));
        var ex = await Assert.ThrowsAsync<InvalidDataException>(
            () => Create(handler).DownloadAsync(new Uri("https://media.example/a.mp4"), MediaKind.Video, TestContext.Current.CancellationToken));
        Assert.Contains("maximum download size", ex.Message);
    }

    [Fact]
    public async Task ChecksContentSignaturePerKind()
    {
        var notMp4 = new StubHandler(_ => Bytes(new byte[20]));
        await Assert.ThrowsAsync<InvalidDataException>(
            () => Create(notMp4).DownloadAsync(new Uri("https://media.example/a.mp4"), MediaKind.Video, TestContext.Current.CancellationToken));

        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0, 0, 0, 0, 0, 0, 0, 0];
        var image = await Create(new StubHandler(_ => Bytes(png, "image/png")))
            .DownloadAsync(new Uri("https://media.example/a.png"), MediaKind.Image, TestContext.Current.CancellationToken);
        Assert.Equal("image/png", image.ContentType);

        await Assert.ThrowsAsync<InvalidDataException>(
            () => Create(new StubHandler(_ => Bytes(Mp4(), "image/png")))
                .DownloadAsync(new Uri("https://media.example/a.png"), MediaKind.Image, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AuxiliaryKindsUseTheSmallerCap()
    {
        var policy = new SafeMediaDownloadPolicy("test", ["media.example"], 1000, MaxAuxiliaryBytes: 5);
        var downloader = new SafeMediaDownloader(
            policy, new HttpClient(new StubHandler(_ => Bytes("1\n00:00 --> 00:01\nhi"u8.ToArray(), "application/x-subrip"))));
        await Assert.ThrowsAsync<InvalidDataException>(
            () => downloader.DownloadAsync(new Uri("https://media.example/a.srt"), MediaKind.Subtitle, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task NonSuccessStatusFails()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        await Assert.ThrowsAsync<HttpRequestException>(
            () => Create(handler).DownloadAsync(new Uri("https://media.example/a.mp4"), MediaKind.Video, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AuthorizerRunsAfterTheUrlWasCheckedAndForEveryRequest()
    {
        var seen = new List<(Uri Uri, string? Header)>();
        var handler = new StubHandler(request =>
        {
            seen.Add((request.RequestUri!, request.Headers.TryGetValues("x-test-key", out var values) ? values.Single() : null));
            return request.RequestUri!.Host == "media.example" ? Redirect("https://cdn.media.example/b.mp4") : Bytes(Mp4());
        });
        var downloader = new SafeMediaDownloader(
            new SafeMediaDownloadPolicy("test", ["media.example"], 1000),
            new HttpClient(handler),
            request =>
            {
                if (request.RequestUri!.Host == "media.example")
                {
                    request.Headers.TryAddWithoutValidation("x-test-key", "k");
                }
            });

        await downloader.DownloadAsync(new Uri("https://media.example/a.mp4"), MediaKind.Video, TestContext.Current.CancellationToken);

        Assert.Equal("k", seen[0].Header);
        Assert.Null(seen[1].Header);
    }

    [Fact]
    public async Task AuthorizerIsNotCalledForARefusedUrl()
    {
        var called = false;
        var downloader = new SafeMediaDownloader(
            new SafeMediaDownloadPolicy("test", ["media.example"], 1000),
            new HttpClient(new StubHandler(_ => Bytes(Mp4()))),
            _ => called = true);

        await Assert.ThrowsAsync<InvalidDataException>(
            () => downloader.DownloadAsync(new Uri("https://evil.example/a.mp4"), MediaKind.Video, TestContext.Current.CancellationToken));

        Assert.False(called);
    }
}

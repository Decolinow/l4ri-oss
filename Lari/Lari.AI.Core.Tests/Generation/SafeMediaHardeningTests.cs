using System.Net;
using Lari.AI.Core.Generation.Download;
using Xunit;

namespace Lari.AI.Core.Tests.Generation;

public sealed class SafeMediaHardeningTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class StubHandler(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond());
    }

    private static HttpResponseMessage Bytes(byte[] content, string? type)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };
        if (type is not null)
        {
            response.Content.Headers.ContentType = new(type);
        }

        return response;
    }

    private static SafeMediaDownloader Create(Func<HttpResponseMessage> respond)
        => new(new SafeMediaDownloadPolicy("test", ["media.example"], 10_000), new HttpClient(new StubHandler(respond)));

    private static readonly Uri Url = new("https://media.example/file");

    [Fact]
    public async Task VideoContentType_ComesFromTheSignature_NotFromTheServerHeader()
    {
        byte[] mp4 = [0, 0, 0, 24, (byte)'f', (byte)'t', (byte)'y', (byte)'p', 1, 2, 3, 4];

        var media = await Create(() => Bytes(mp4, "video/x-evil")).DownloadAsync(Url, MediaKind.Video, Ct);
        var noHeader = await Create(() => Bytes(mp4, null)).DownloadAsync(Url, MediaKind.Video, Ct);

        Assert.Equal("video/mp4", media.ContentType);
        Assert.Equal("video/mp4", noHeader.ContentType);
    }

    [Theory]
    [InlineData(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0, 0, 0, 0, 0, 0, 0, 0 }, "image/png")]
    [InlineData(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0, 0, 0, 0, 0, 0, 0, 0 }, "image/jpeg")]
    [InlineData(new byte[] { (byte)'R', (byte)'I', (byte)'F', (byte)'F', 0, 0, 0, 0, (byte)'W', (byte)'E', (byte)'B', (byte)'P' }, "image/webp")]
    public async Task ImageContentType_ComesFromTheSignature(byte[] content, string expected)
    {
        var media = await Create(() => Bytes(content, "text/html")).DownloadAsync(Url, MediaKind.Image, Ct);

        Assert.Equal(expected, media.ContentType);
    }

    [Fact]
    public async Task Subtitle_IsAcceptedOnlyAsSrtText()
    {
        var srt = "﻿1\r\n00:00:01,000 --> 00:00:02,500\r\nHello\r\n\r\n2\r\n00:00:03,000 --> 00:00:04,000\r\nWorld\r\n"u8.ToArray();
        var ok = await Create(() => Bytes("1\n00:00:01,000 --> 00:00:02,500\nHello\n"u8.ToArray(), "text/plain")).DownloadAsync(Url, MediaKind.Subtitle, Ct);
        Assert.Equal("application/x-subrip", ok.ContentType);
        await Create(() => Bytes(srt, null)).DownloadAsync(Url, MediaKind.Subtitle, Ct);

        foreach (var bad in new[]
        {
            "<html>not subtitles</html>"u8.ToArray(),
            "hello world"u8.ToArray(),
            "1\nno time line\nHello"u8.ToArray(),
            "x\n00:00:01,000 --> 00:00:02,500\nHello"u8.ToArray(),
            new byte[] { (byte)'1', (byte)'\n', 0xFF, 0xFE, 0xFD },
            "1\n00:00:01,000 --> 00:00:02,500\nHe\0llo"u8.ToArray(),
            "MZ\0\0\u0003"u8.ToArray()
        })
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => Create(() => Bytes(bad, "application/x-subrip")).DownloadAsync(Url, MediaKind.Subtitle, Ct));
        }
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.1.2.3")]
    [InlineData("172.16.0.1")]
    [InlineData("192.168.0.9")]
    [InlineData("169.254.169.254")]
    [InlineData("100.100.100.200")]
    [InlineData("100.64.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("224.0.0.1")]
    [InlineData("::1")]
    [InlineData("::")]
    [InlineData("fe80::1")]
    [InlineData("fd00:ec2::254")]
    [InlineData("fc00::1")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("::ffff:169.254.169.254")]
    [InlineData("64:ff9b::a9fe:a9fe")]
    [InlineData("2002:7f00:1::1")]
    [InlineData("2001:0:4136:e378:8000:63bf:5601:5601")]
    public void Guard_ForbidsNonPublicDestinations(string address)
        => Assert.True(DownloadDestinationGuard.IsForbidden(IPAddress.Parse(address)));

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("93.184.216.34")]
    [InlineData("2606:2800:220:1:248:1893:25c8:1946")]
    [InlineData("::ffff:8.8.8.8")]
    public void Guard_AllowsPublicDestinations(string address)
        => Assert.False(DownloadDestinationGuard.IsForbidden(IPAddress.Parse(address)));

    [Fact]
    public async Task ResolveAllowed_RefusesANameWithAForbiddenOrMixedAnswer_AndNoAnswer()
    {
        static Func<string, CancellationToken, Task<IPAddress[]>> Resolver(params string[] answers)
            => (_, _) => Task.FromResult(answers.Select(IPAddress.Parse).ToArray());

        var ok = await DownloadDestinationGuard.ResolveAllowedAsync("cdn.example", Resolver("93.184.216.34"), Ct);
        Assert.Single(ok);

        await Assert.ThrowsAsync<HttpRequestException>(
            () => DownloadDestinationGuard.ResolveAllowedAsync("cdn.example", Resolver("10.0.0.5"), Ct));
        await Assert.ThrowsAsync<HttpRequestException>(
            () => DownloadDestinationGuard.ResolveAllowedAsync("cdn.example", Resolver("93.184.216.34", "127.0.0.1"), Ct));
        await Assert.ThrowsAsync<HttpRequestException>(
            () => DownloadDestinationGuard.ResolveAllowedAsync("cdn.example", Resolver(), Ct));
        await Assert.ThrowsAsync<HttpRequestException>(
            () => DownloadDestinationGuard.ResolveAllowedAsync("169.254.169.254", Resolver("93.184.216.34"), Ct));
    }

    [Fact]
    public async Task TheHandler_RefusesAPublicNameThatResolvesToAPrivateAddress_WithoutConnecting()
    {
        var resolved = new List<string>();
        using var handler = SafeMediaHttpHandler.Create(resolver: (host, _) =>
        {
            resolved.Add(host);
            return Task.FromResult(new[] { IPAddress.Parse("127.0.0.1") });
        });
        using var client = new HttpClient(handler);

        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("https://rebind.example/file", Ct));

        Assert.Equal(["rebind.example"], resolved);
        Assert.False(handler.AllowAutoRedirect);
        Assert.NotNull(handler.ConnectCallback);
    }

    [Fact]
    public void TheHandler_CanBeCreatedWithoutTheGuard_ForAnEgressProxy()
    {
        using var handler = SafeMediaHttpHandler.Create(allowPrivateDestinations: true);

        Assert.False(handler.AllowAutoRedirect);
        Assert.Null(handler.ConnectCallback);
    }

    [Fact]
    public void HostPolicy_TenantMayOnlyNarrowTheOperatorList()
    {
        IReadOnlyList<string> operatorHosts = ["fal.media", "cdn.example"];

        Assert.Equal(operatorHosts, SafeMediaHostPolicy.Narrow(operatorHosts, null));
        Assert.Equal(operatorHosts, SafeMediaHostPolicy.Narrow(operatorHosts, []));
        Assert.Equal(["v3.fal.media"], SafeMediaHostPolicy.Narrow(operatorHosts, ["v3.fal.media"]));
        Assert.Equal(["fal.media"], SafeMediaHostPolicy.Narrow(operatorHosts, [".fal.media", "evil.example", "notfal.media"]));
        Assert.Empty(SafeMediaHostPolicy.Narrow(operatorHosts, ["evil.example", "127.0.0.1"]));
    }

    [Fact]
    public void HostPolicy_ParsesCommaSeparatedAndIndexedValues()
    {
        Assert.Equal(["a.example", "b.example", "c.example"], SafeMediaHostPolicy.Parse("a.example, b.example,", [" c.example", null, ""]));
        Assert.Empty(SafeMediaHostPolicy.Parse(null));
    }
}

using System.Net;
using Lari.AI.Providers.Pollinations.Configuration;
using Lari.AI.Providers.Pollinations.Media;
using Lari.AI.Testing.Http;
using Xunit;

using LariImageGenerationRequest = Lari.AI.Core.Generation.Domain.ImageGenerationRequest;

namespace Lari.AI.Providers.Pollinations.Tests;

/// <summary>A result URL named by the provider response is fetched without the bearer key that the shared client carries.</summary>
public sealed class PollinationsImageDownloadTests
{
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");

    [Fact]
    public async Task A_url_result_is_downloaded_without_the_bearer_key()
    {
        var api = new FakeHttpMessageHandler(_ => HttpResponses.Json(HttpStatusCode.OK, "{\"data\":[{\"url\":\"https://cdn.example/out.png\"}]}"));
        var download = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(Png) { Headers = { ContentType = new("image/png") } }
        });
        var client = new PollinationsImageGenerationClient(
            new PollinationsOptions { ApiKey = "secret-key", BaseUrl = "https://pollinations.test", DownloadHostAllowlist = ["cdn.example"] },
            new HttpClient(api),
            new HttpClient(download));

        var result = await client.GenerateAsync(new LariImageGenerationRequest("cube", []), TestContext.Current.CancellationToken);

        Assert.Single(result.Images);
        Assert.Equal("Bearer secret-key", api.Requests[0].Header("Authorization"));
        var fetched = Assert.Single(download.Requests);
        Assert.Equal("cdn.example", fetched.Uri!.Host);
        Assert.Null(fetched.Header("Authorization"));
    }

    [Fact]
    public async Task A_url_result_on_a_host_outside_the_list_is_refused_without_a_request()
    {
        var api = new FakeHttpMessageHandler(_ => HttpResponses.Json(HttpStatusCode.OK, "{\"data\":[{\"url\":\"https://elsewhere.example/out.png\"}]}"));
        var download = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Png) });
        var client = new PollinationsImageGenerationClient(
            new PollinationsOptions { ApiKey = "secret-key", BaseUrl = "https://pollinations.test", DownloadHostAllowlist = ["cdn.example"] },
            new HttpClient(api),
            new HttpClient(download));

        await Assert.ThrowsAsync<InvalidDataException>(() => client.GenerateAsync(
            new LariImageGenerationRequest("cube", []), TestContext.Current.CancellationToken));

        Assert.Empty(download.Requests);
    }

    [Theory]
    [InlineData("3:2", "1536x1024")]
    [InlineData("2:3", "1024x1536")]
    [InlineData("1:1", "1024x1024")]
    [InlineData(null, "1024x1024")]
    public async Task A_supported_aspect_ratio_is_sent_as_its_size(string? ratio, string size)
    {
        var api = new FakeHttpMessageHandler(_ => HttpResponses.Json(HttpStatusCode.OK, "{\"data\":[{\"b64_json\":\"" + Convert.ToBase64String(Png) + "\"}]}"));
        var client = new PollinationsImageGenerationClient(
            new PollinationsOptions { ApiKey = "secret-key", BaseUrl = "https://pollinations.test" },
            new HttpClient(api),
            new HttpClient(new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound))));

        await client.GenerateAsync(new LariImageGenerationRequest("cube", [], AspectRatio: ratio), TestContext.Current.CancellationToken);

        Assert.Contains($"\"size\":\"{size}\"", api.Requests[0].Body);
    }

    [Theory]
    [InlineData("16:9", "3:2")]
    [InlineData("9:16", "2:3")]
    [InlineData("3:2", null)]
    public async Task An_approximated_aspect_ratio_is_named_in_the_warnings_of_the_result(string ratio, string? usedAs)
    {
        var api = new FakeHttpMessageHandler(_ => HttpResponses.Json(HttpStatusCode.OK, "{\"data\":[{\"b64_json\":\"" + Convert.ToBase64String(Png) + "\"}]}"));
        var client = new PollinationsImageGenerationClient(
            new PollinationsOptions { ApiKey = "secret-key", BaseUrl = "https://pollinations.test" },
            new HttpClient(api),
            new HttpClient(new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound))));

        var result = await client.GenerateAsync(new LariImageGenerationRequest("cube", [], AspectRatio: ratio), TestContext.Current.CancellationToken);

        if (usedAs is null)
        {
            Assert.Empty(result.Warnings);
        }
        else
        {
            var warning = Assert.Single(result.Warnings);
            Assert.Contains(ratio, warning);
            Assert.Contains(usedAs, warning);
        }
    }

    [Fact]
    public async Task An_aspect_ratio_without_a_size_is_refused_and_lists_the_accepted_ones()
    {
        var api = new FakeHttpMessageHandler(_ => HttpResponses.Json(HttpStatusCode.OK, "{}"));
        var client = new PollinationsImageGenerationClient(
            new PollinationsOptions { ApiKey = "secret-key", BaseUrl = "https://pollinations.test" },
            new HttpClient(api),
            new HttpClient(new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound))));

        var error = await Assert.ThrowsAsync<ArgumentException>(() => client.GenerateAsync(
            new LariImageGenerationRequest("cube", [], AspectRatio: "4:5"), TestContext.Current.CancellationToken));

        Assert.Contains("4:5", error.Message);
        Assert.Contains("1:1, 3:2, 2:3", error.Message);
        Assert.Empty(api.Requests);
    }

    [Theory]
    [InlineData("file:///etc/passwd")]
    [InlineData("//cdn.example/out.png")]
    [InlineData("not a url")]
    public async Task A_result_url_that_is_not_absolute_http_is_refused(string url)
    {
        var api = new FakeHttpMessageHandler(_ => HttpResponses.Json(HttpStatusCode.OK, "{\"data\":[{\"url\":\"" + url + "\"}]}"));
        var download = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var client = new PollinationsImageGenerationClient(
            new PollinationsOptions { ApiKey = "secret-key", BaseUrl = "https://pollinations.test" },
            new HttpClient(api),
            new HttpClient(download));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            client.GenerateAsync(new LariImageGenerationRequest("cube", []), TestContext.Current.CancellationToken));

        Assert.Empty(download.Requests);
    }
}

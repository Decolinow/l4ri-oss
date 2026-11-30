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
            new PollinationsOptions { ApiKey = "secret-key", BaseUrl = "https://pollinations.test" },
            new HttpClient(api),
            new HttpClient(download));

        var result = await client.GenerateAsync(new LariImageGenerationRequest("cube", []), TestContext.Current.CancellationToken);

        Assert.Single(result.Images);
        Assert.Equal("Bearer secret-key", api.Requests[0].Header("Authorization"));
        var fetched = Assert.Single(download.Requests);
        Assert.Equal("cdn.example", fetched.Uri!.Host);
        Assert.Null(fetched.Header("Authorization"));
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

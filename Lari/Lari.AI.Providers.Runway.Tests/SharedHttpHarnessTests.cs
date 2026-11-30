using System.Net;
using System.Text;
using Lari.AI.Testing.Http;
using Xunit;

namespace Lari.AI.Providers.Runway.Tests;

public sealed class SharedHttpHarnessTests
{
    [Fact]
    public async Task RecordsMethodUriHeadersAndBodyOfEveryRequest()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Json(HttpStatusCode.OK, "{}"));
        using var client = new HttpClient(handler);
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://a.test/x")
        {
            Content = new StringContent("{\"a\":1}", Encoding.UTF8, "application/json")
        };
        request.Headers.Add("X-Test", "1");

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, handler.Requests[0].Method);
        Assert.Equal("/x", handler.Requests[0].Uri!.AbsolutePath);
        Assert.Equal("1", handler.Requests[0].Header("x-test"));
        Assert.Equal("application/json; charset=utf-8", handler.Requests[0].Header("Content-Type"));
        Assert.Equal("{\"a\":1}", handler.Requests[0].Body);
        Assert.Equal(Encoding.UTF8.GetBytes("{\"a\":1}"), handler.Requests[0].BodyBytes);
    }

    [Fact]
    public async Task BytesAndStatusResponsesCarryTheirContent()
    {
        var handler = new FakeHttpMessageHandler(request => request.RequestUri!.AbsolutePath == "/bytes"
            ? HttpResponses.Bytes([1, 2, 3], "audio/mpeg")
            : HttpResponses.Status(HttpStatusCode.TooManyRequests, TimeSpan.FromSeconds(7)));
        using var client = new HttpClient(handler);

        using var bytes = await client.GetAsync("https://a.test/bytes", TestContext.Current.CancellationToken);
        using var limited = await client.GetAsync("https://a.test/limited", TestContext.Current.CancellationToken);

        Assert.Equal([1, 2, 3], await bytes.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));
        Assert.Equal("audio/mpeg", bytes.Content.Headers.ContentType!.MediaType);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(7), limited.Headers.RetryAfter!.Delta);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(string.Empty, handler.Requests[0].Body);
    }
}

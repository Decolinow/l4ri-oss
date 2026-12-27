using System.Net;
using System.Net.Http.Headers;
using Lari.AI.Core.Providers.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Providers;

public sealed class TransientHttpRetryHandlerTests
{
    [Theory]
    [InlineData("GET", HttpStatusCode.ServiceUnavailable, 2)]
    [InlineData("GET", HttpStatusCode.TooManyRequests, 2)]
    [InlineData("GET", HttpStatusCode.BadRequest, 1)]
    [InlineData("POST", HttpStatusCode.TooManyRequests, 2)]
    [InlineData("POST", HttpStatusCode.ServiceUnavailable, 1)]
    [InlineData("POST", HttpStatusCode.GatewayTimeout, 1)]
    [InlineData("DELETE", HttpStatusCode.BadGateway, 1)]
    public async Task OnlyARequestThatIsSafeToSendAgainIsRepeatedOnce(string method, HttpStatusCode status, int sends)
    {
        var server = new Server(_ => new HttpResponseMessage(status));
        var waits = new List<TimeSpan>();

        using var response = await SendAsync(server, waits, new HttpMethod(method));

        Assert.Equal(status, response.StatusCode);
        Assert.Equal(sends, server.Bodies.Count);
        Assert.Equal(sends - 1, waits.Count);
        if (method == "POST") Assert.All(server.Bodies, body => Assert.Equal("payload", body));
    }

    [Fact]
    public async Task TheRepeatWaitsAsTheAnswerAsksAndReturnsAnAnswerThatAsksForTooLong()
    {
        var waits = new List<TimeSpan>();
        var asked = TimeSpan.FromSeconds(7);
        var server = new Server(count => Limited(count == 1 ? asked : TimeSpan.FromHours(1)));

        using var response = await SendAsync(server, waits, HttpMethod.Post);

        Assert.Equal([asked], waits);
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);

        var tooLong = new Server(_ => Limited(TimeSpan.FromHours(1)));
        using var refused = await SendAsync(tooLong, waits, HttpMethod.Post);
        Assert.Single(tooLong.Bodies);

        static HttpResponseMessage Limited(TimeSpan retryAfter)
        {
            var answer = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            answer.Headers.RetryAfter = new RetryConditionHeaderValue(retryAfter);
            return answer;
        }
    }

    [Fact]
    public async Task AFailedConnectionIsRepeatedForAReadOnly()
    {
        var reading = new Server(count => count == 1 ? throw new HttpRequestException("down") : new HttpResponseMessage(HttpStatusCode.OK));
        using var read = await SendAsync(reading, [], HttpMethod.Get);
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);

        var writing = new Server(_ => throw new HttpRequestException("down"));
        await Assert.ThrowsAsync<HttpRequestException>(() => SendAsync(writing, [], HttpMethod.Post));
        Assert.Single(writing.Bodies);
    }

    private static async Task<HttpResponseMessage> SendAsync(Server server, List<TimeSpan> waits, HttpMethod method)
    {
        using var client = new HttpClient(new TransientHttpRetryHandler((wait, _) =>
        {
            waits.Add(wait);
            return Task.CompletedTask;
        }) { InnerHandler = server });
        using var request = new HttpRequestMessage(method, "https://provider.test/jobs");
        if (method == HttpMethod.Post) request.Content = new StringContent("payload");
        return await client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private sealed class Server(Func<int, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken));
            return answer(Bodies.Count);
        }
    }
}

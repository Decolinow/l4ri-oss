using System.Net;
using System.Text;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.Anthropic.Chat;
using Lari.AI.Providers.Anthropic.Configuration;
using Xunit;

namespace Lari.AI.Providers.Anthropic.Tests;

public sealed class AnthropicModelCatalogTests
{
    private static AnthropicChatClient Client(Func<HttpRequestMessage, string> respond, List<Uri>? requests = null)
        => new(new AnthropicOptions { ApiKey = "k", Model = "m" }, new HttpClient(new Handler(respond, requests)));

    [Fact]
    public async Task FollowsPaginationAndDeduplicates()
    {
        var requests = new List<Uri>();
        using var client = Client(request => request.RequestUri!.Query.Contains("after_id=b")
            ? """{"data":[{"id":"c","display_name":"Model C"},{"id":"b"}],"has_more":false,"last_id":"c"}"""
            : """{"data":[{"id":"a","display_name":"Model A","max_input_tokens":200000},{"id":"b"}],"has_more":true,"last_id":"b"}""", requests);

        var models = await client.ListModelsAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["a", "b", "c"], models.Select(model => model.Id));
        Assert.Equal("Model A", models[0].Name);
        Assert.Equal(200_000, models[0].ContextLength);
        Assert.DoesNotContain("temperature", models[0].SupportedParameters!);
        Assert.Equal("b", models[1].Name);
        Assert.Equal(2, requests.Count);
        Assert.StartsWith("/v1/models", requests[0].AbsolutePath);
    }

    [Fact]
    public async Task RejectsStuckCursorAndMalformedPayloads()
    {
        using var stuck = Client(_ => """{"data":[{"id":"a"}],"has_more":true,"last_id":"a"}""");
        await Assert.ThrowsAsync<LariException>(() => stuck.ListModelsAsync(TestContext.Current.CancellationToken));
        using var malformed = Client(_ => """{"models":[]}""");
        await Assert.ThrowsAsync<LariException>(() => malformed.ListModelsAsync(TestContext.Current.CancellationToken));
    }

    private sealed class Handler(Func<HttpRequestMessage, string> respond, List<Uri>? requests) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            requests?.Add(request.RequestUri!);
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("k", request.Headers.GetValues("x-api-key").Single());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(respond(request), Encoding.UTF8, "application/json")
            });
        }
    }
}

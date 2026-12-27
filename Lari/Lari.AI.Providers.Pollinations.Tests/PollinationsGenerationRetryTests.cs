using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Providers.Pollinations.Configuration;
using Lari.AI.Providers.Pollinations.Exceptions;
using Lari.AI.Providers.Pollinations.Media;
using Lari.AI.Providers.Pollinations.Models;
using Lari.AI.Testing.Http;
using Xunit;

using LariImageGenerationRequest = Lari.AI.Core.Generation.Domain.ImageGenerationRequest;

namespace Lari.AI.Providers.Pollinations.Tests;

/// <summary>
/// Billable generation requests are never retried: a 504 can arrive after the
/// provider has completed and charged for the job, so a retry would bill it again.
/// Only idempotent discovery GETs keep the transient retry.
/// </summary>
public sealed class PollinationsGenerationRetryTests
{
    private const string BaseUrl = "https://pollinations.test";

    [Fact]
    public async Task Image_generation_POST_returning_504_is_attempted_once()
    {
        var handler = new FakeHttpMessageHandler(_ => Respond(HttpStatusCode.GatewayTimeout));
        var client = new PollinationsImageGenerationClient(
            new PollinationsOptions { BaseUrl = BaseUrl, MaxRetries = 3, RetryBaseDelaySeconds = 1 },
            new HttpClient(handler));

        await Assert.ThrowsAsync<PollinationsException>(() =>
            client.GenerateAsync(new LariImageGenerationRequest("red cube", [], Count: 1), TestContext.Current.CancellationToken));

        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Speech_POST_returning_500_is_attempted_once()
    {
        var handler = new FakeHttpMessageHandler(_ => Respond(HttpStatusCode.InternalServerError));
        var client = new PollinationsSpeechSynthesisClient(
            new PollinationsOptions { BaseUrl = BaseUrl, MaxRetries = 3, RetryBaseDelaySeconds = 1 },
            new HttpClient(handler));

        await Assert.ThrowsAsync<PollinationsException>(() =>
            client.SynthesizeAsync(new SpeechSynthesisRequest("hi"), TestContext.Current.CancellationToken));

        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Video_generation_GET_returning_504_is_attempted_once()
    {
        // The video endpoint is a GET, but it starts a billable generation job, so it is not retried either.
        var handler = new FakeHttpMessageHandler(_ => Respond(HttpStatusCode.GatewayTimeout));
        var client = new PollinationsVideoGenerationClient(
            new PollinationsOptions { BaseUrl = BaseUrl, MaxRetries = 3, RetryBaseDelaySeconds = 1 },
            new HttpClient(handler));

        await Assert.ThrowsAsync<PollinationsException>(() =>
            client.GenerateAsync(new VideoGenerationRequest("a cat", [], DurationSeconds: 4), TestContext.Current.CancellationToken));

        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Model_catalog_idempotent_GET_returning_504_is_still_retried()
    {
        // Positive control: a discovery GET is idempotent, so one transient 504 is retried and then succeeds.
        var modelCalls = 0;
        var handler = new FakeHttpMessageHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath != "/v1/models")
            {
                return Respond(HttpStatusCode.OK, "[]");
            }

            if (Interlocked.Increment(ref modelCalls) == 1)
            {
                var transient = Respond(HttpStatusCode.GatewayTimeout);
                transient.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
                return transient;
            }

            return Respond(HttpStatusCode.OK, """{"data":[{"id":"openai","name":"OpenAI"}]}""");
        });
        using var catalog = new PollinationsModelCatalog(
            new PollinationsOptions { BaseUrl = BaseUrl, MaxRetries = 3, RetryBaseDelaySeconds = 1 },
            new HttpClient(handler));

        var models = await catalog.GetModelsAsync(TestContext.Current.CancellationToken);

        Assert.Contains(models, model => model.Id == "openai");
        Assert.Equal(2, Volatile.Read(ref modelCalls));
    }

    private static HttpResponseMessage Respond(HttpStatusCode status, string body = """{"error":"gateway timeout"}""")
        => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}

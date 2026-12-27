using System.Net;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Providers.OpenAI.Configuration;
using Lari.AI.Providers.OpenAI.Image;
using Lari.AI.Testing.Http;
using Xunit;

namespace Lari.AI.Providers.OpenAI.Tests;

public sealed class OpenAIImageBoundedAnswerTests
{
    [Fact]
    public async Task AnAnswerThatDeclaresMoreThanTheLimitIsNotRead()
    {
        var handler = new FakeHttpMessageHandler(_ =>
        {
            var content = new StreamContent(new MemoryStream("""{"data":[{"b64_json":"aGVsbG8="}]}"""u8.ToArray()));
            content.Headers.ContentLength = 2L * 1024 * 1024 * 1024;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });
        var client = new OpenAIImageGenerationClient(
            new OpenAIOptions { ApiKey = "secret", BaseUrl = "https://api.example.test/v1" }, new HttpClient(handler));

        await Assert.ThrowsAsync<InvalidDataException>(() => client.GenerateAsync(
            new ImageGenerationRequest("red bicycle", []), TestContext.Current.CancellationToken));
    }
}

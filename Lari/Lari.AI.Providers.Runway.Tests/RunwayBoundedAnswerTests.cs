using System.Net;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Providers.Runway.Configuration;
using Lari.AI.Providers.Runway.Video;
using Lari.AI.Testing.Http;
using Xunit;

namespace Lari.AI.Providers.Runway.Tests;

public sealed class RunwayBoundedAnswerTests
{
    [Fact]
    public async Task AHugeTaskAnswerIsRefused()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Json(
            HttpStatusCode.OK, "{\"status\":\"RUNNING\",\"note\":\"" + new string('x', 5_000_000) + "\"}"));
        var client = new RunwayVideoGenerationClient(new RunwayOptions { ApiKey = "secret" }, new HttpClient(handler));

        await Assert.ThrowsAsync<InvalidDataException>(() => client.GetStatusAsync(
            new GenerationJobHandle("task-1", "runway"), TestContext.Current.CancellationToken));
    }
}

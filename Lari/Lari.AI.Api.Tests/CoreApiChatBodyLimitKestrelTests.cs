using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Lari.AI.Api.Controllers;
using Lari.AI.Runtime.Conversations.LargeInput;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>The request body limit of the run-creation endpoint follows Lari:Chat:MaxInputCharacters on a real Kestrel.</summary>
public sealed class CoreApiChatBodyLimitKestrelTests
{
    [Fact]
    public async Task ABodyBeyondTheConfiguredLimit_GetsTheDocumented413_NotKestrelsDefaultOf30MiB()
    {
        var options = new ChatInputOptions { MaxInputCharacters = 1_000 };
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(System.Net.IPAddress.Loopback, 0));
        builder.Logging.ClearProviders();
        builder.Services.AddControllers().AddApplicationPart(typeof(BodyLimitProbeController).Assembly);
        builder.Services.AddSingleton(options);

        await using var app = builder.Build();
        app.MapControllers();
        await app.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            var address = Assert.Single(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses);
            using var client = new HttpClient { BaseAddress = new Uri(address) };

            // The limit is 1,000 characters at six bytes each plus 4 MiB for attachments; a 6 MiB body is past it.
            var oversized = new string('a', 6 * 1024 * 1024);
            // Expect: 100-continue lets Kestrel answer before the body is sent, so the client always sees the 413.
            using var request = new HttpRequestMessage(HttpMethod.Post, "/probe/runs")
            {
                Content = new StringContent("{\"input\":\"" + oversized + "\"}", Encoding.UTF8, "application/json")
            };
            request.Headers.ExpectContinue = true;
            using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
            Assert.Equal("input_too_large", body.GetProperty("code").GetString());
            Assert.Equal(1_000, body.GetProperty("maxCharacters").GetInt32());

            // A body within the limit still reaches the action, which applies the character limit itself.
            using var fits = await client.PostAsJsonAsync("/probe/runs", new { input = new string('a', 900) }, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, fits.StatusCode);
        }
        finally
        {
            await app.StopAsync(TestContext.Current.CancellationToken);
        }
    }
}

[ApiController]
[Route("probe/runs")]
public sealed class BodyLimitProbeController : ControllerBase
{
    [HttpPost]
    [TypeFilter(typeof(ChatRequestSizeFilter))]
    public IActionResult Post([FromBody] ProbeRequest request) => Ok(new { length = request.Input.Length });
}

public sealed record ProbeRequest(string Input);

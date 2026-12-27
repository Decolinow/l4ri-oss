using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace Lari.AI.Testing.FakeHomeAssistant.Tests;

public sealed class FakeHomeAssistantRestTests
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    private static HttpClient Client(FakeHomeAssistantServer home, string token = FakeHomeAssistantServer.DefaultToken)
    {
        var client = new HttpClient { BaseAddress = home.BaseUrl };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonNode> ReadAsync(HttpResponseMessage response)
        => JsonNode.Parse(await response.Content.ReadAsStringAsync(Cancellation))!;

    private static StringContent Body(string json) => new(json, Encoding.UTF8, "application/json");

    [Fact]
    public async Task ApiAndConfig_Answer()
    {
        await using var home = new FakeHomeAssistantServer();
        using var client = Client(home);

        var api = await ReadAsync(await client.GetAsync("/api/", Cancellation));
        var config = await ReadAsync(await client.GetAsync("/api/config", Cancellation));

        Assert.Equal("API running.", api["message"]!.ToString());
        Assert.Equal(home.Version, config["version"]!.ToString());
        Assert.Equal(home.TimeZone, config["time_zone"]!.ToString());
    }

    [Fact]
    public async Task States_HaveEveryDomainAndLeaveDisabledOut()
    {
        await using var home = new FakeHomeAssistantServer();
        using var client = Client(home);

        var states = (await ReadAsync(await client.GetAsync("/api/states", Cancellation))).AsArray();
        var ids = states.Select(state => state!["entity_id"]!.ToString()).ToList();
        var domains = ids.Select(id => id.Split('.')[0]).ToHashSet(StringComparer.Ordinal);

        string[] expected =
        [
            "light", "switch", "fan", "media_player", "scene", "climate", "cover", "vacuum", "water_heater", "humidifier", "lock",
            "alarm_control_panel", "camera", "siren", "valve", "script", "automation", "sensor", "binary_sensor", "weather", "sun",
            "person", "device_tracker", "zone"
        ];
        Assert.All(expected, domain => Assert.Contains(domain, domains));
        Assert.DoesNotContain("light.disabled", ids);
        var missing = await client.GetAsync("/api/states/light.missing", Cancellation);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task Service_ChangesTheStateAndIsRecorded()
    {
        await using var home = new FakeHomeAssistantServer();
        using var client = Client(home);

        var response = await client.PostAsync(
            "/api/services/light/turn_on", Body("""{"entity_id":"light.living_room","brightness":100}"""), Cancellation);

        var changed = (await ReadAsync(response)).AsArray();
        Assert.Equal("on", Assert.Single(changed)!["state"]!.ToString());
        Assert.Equal("on", home.Find("light.living_room")!.State);
        var call = Assert.Single(home.Calls);
        Assert.Equal(FakeHomeTransport.Rest, call.Transport);
        Assert.Equal(["light.living_room"], call.EntityIds);
        Assert.Equal(100, call.Data["brightness"]!.GetValue<int>());
        Assert.False(call.Data.ContainsKey("entity_id"));
    }

    [Fact]
    public async Task Service_ReturnResponseMustMatchTheAction()
    {
        await using var home = new FakeHomeAssistantServer();
        using var client = Client(home);
        const string weather = """{"entity_id":"weather.home","type":"daily"}""";

        var without = await client.PostAsync("/api/services/weather/get_forecasts", Body(weather), Cancellation);
        var with = await client.PostAsync("/api/services/weather/get_forecasts?return_response", Body(weather), Cancellation);
        var unsupported = await client.PostAsync(
            "/api/services/light/turn_on?return_response", Body("""{"entity_id":"light.kitchen"}"""), Cancellation);
        var unknown = await client.PostAsync("/api/services/light/explode", Body("{}"), Cancellation);

        Assert.Equal(HttpStatusCode.BadRequest, without.StatusCode);
        Assert.NotNull((await ReadAsync(with))["service_response"]!["weather.home"]);
        Assert.Equal(HttpStatusCode.BadRequest, unsupported.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
    }

    [Fact]
    public async Task WrongOrRejectedToken_Gets401()
    {
        await using var home = new FakeHomeAssistantServer();
        using var wrong = Client(home, "nope");
        using var right = Client(home);

        Assert.Equal(HttpStatusCode.Unauthorized, (await wrong.GetAsync("/api/", Cancellation)).StatusCode);
        home.RejectToken = true;
        Assert.Equal(HttpStatusCode.Unauthorized, (await right.GetAsync("/api/", Cancellation)).StatusCode);
        home.RejectToken = false;
        Assert.Equal(HttpStatusCode.OK, (await right.GetAsync("/api/", Cancellation)).StatusCode);
    }

    [Fact]
    public async Task Offline_DropsRequestsUntilItComesBack()
    {
        await using var home = new FakeHomeAssistantServer();
        using var client = Client(home);

        home.Offline = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("/api/", Cancellation));
        home.Offline = false;

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/", Cancellation)).StatusCode);
    }

    [Fact]
    public async Task Slow_AnswersAfterTheDelay()
    {
        await using var home = new FakeHomeAssistantServer { Slow = true };
        using var client = Client(home);
        using var impatient = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        impatient.CancelAfter(TimeSpan.FromMilliseconds(200));

        Assert.Equal(TimeSpan.FromSeconds(3), home.SlowDelay);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetAsync("/api/", impatient.Token));
    }
}

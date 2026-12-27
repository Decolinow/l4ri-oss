using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace Lari.AI.Api.Tests;

public sealed class CoreApiImageInputSettingsJourneyTests
{
    [Fact]
    public async Task GetReturnsNativeForAnUnconfiguredTenant()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;

        using var response = await tenant.Client.GetAsync("/api/admin/image-input-settings", cancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        Assert.Equal("Native", body.RootElement.GetProperty("mode").GetString());
    }

    [Fact]
    public async Task PutStoresTheModeAndTheVisionModelAndGetReadsThemBack()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;

        using var put = await tenant.Client.PutAsJsonAsync(
            "/api/admin/image-input-settings",
            new { mode = "DescribeOnAttach", visionClientName = " anthropic ", visionModelId = "" },
            cancellationToken);

        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        using var get = await tenant.Client.GetAsync("/api/admin/image-input-settings", cancellationToken);
        using var body = JsonDocument.Parse(await get.Content.ReadAsStringAsync(cancellationToken));
        Assert.Equal("DescribeOnAttach", body.RootElement.GetProperty("mode").GetString());
        Assert.Equal("anthropic", body.RootElement.GetProperty("visionClientName").GetString());
        Assert.Equal(JsonValueKind.Null, body.RootElement.GetProperty("visionModelId").ValueKind);
    }

    [Fact]
    public async Task PutRejectsAnOverlongName()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;

        using var put = await tenant.Client.PutAsJsonAsync(
            "/api/admin/image-input-settings",
            new { mode = "ToolOnly", visionModelId = new string('m', 129) },
            cancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, put.StatusCode);
    }
}

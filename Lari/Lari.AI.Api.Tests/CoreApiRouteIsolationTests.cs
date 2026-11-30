using System.Net;
using Xunit;

namespace Lari.AI.Api.Tests;

public sealed class CoreApiRouteIsolationTests
{
    [Fact]
    public async Task CoreHost_DoesNotDiscoverRoutesOutsideTheOpenModules()
    {
        using var factory = new CoreApiFactory();
        await using var administrator = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;

        var foreignRoutes = new[]
        {
            "/api/partner-module/review-queue",
            "/api/partner-module/sync/provider-a/account-a",
            "/api/partner-extra-module/review-queue",
            "/api/partner-signals-module/catalog",
            $"/api/partner-module/items/{Guid.NewGuid():N}/signals"
        };

        foreach (var route in foreignRoutes)
        {
            using var response = await administrator.Client.GetAsync(route, cancellationToken);

            // The host has a global authorization fallback, so anonymous
            // requests to unknown paths return 401. An authenticated request
            // reaches endpoint selection and distinguishes a missing route.
            Assert.True(response.StatusCode == HttpStatusCode.NotFound,
                $"Expected no OSS route for {route}, got {(int)response.StatusCode} ({response.StatusCode}).");
        }
    }
}

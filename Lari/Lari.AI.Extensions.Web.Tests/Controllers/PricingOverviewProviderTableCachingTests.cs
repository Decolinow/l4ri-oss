using System.Security.Claims;
using System.Text.Json;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Billing.Catalog;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Runtime.Billing.Application;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

/// <summary>
/// The pricing overview reads each provider price table through the pricing service, which caches it: a provider whose table is a live download
/// (a regional price list, a community catalog) is fetched once per cache window, not once per request.
/// </summary>
public sealed class PricingOverviewProviderTableCachingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class CountingProvider(string name, int models) : IPricingProvider
    {
        public int TableReads { get; private set; }

        public string ProviderName => name;

        public Task<ModelPricing?> GetPricingAsync(string modelId, CancellationToken cancellationToken = default)
            => Task.FromResult<ModelPricing?>(null);

        public Task<IEnumerable<ModelPricing>> GetAllPricingAsync(CancellationToken cancellationToken = default)
        {
            TableReads++;
            return Task.FromResult<IEnumerable<ModelPricing>>(
                Enumerable.Range(0, models).Select(index => new ModelPricing($"vendor/model-{index}", 1m + index, 2m)).ToArray());
        }
    }

    private static PricingOverviewAdminController Controller(CountingProvider provider)
    {
        var providers = new IPricingProvider[] { provider };
        var service = new PricingService(providers, TimeSpan.FromHours(1), PricingCatalog.Embedded);
        return new PricingOverviewAdminController(pricing: service, providers: providers)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([], "test")) }
            }
        };
    }

    private static int RowsOf(IActionResult result, string provider)
    {
        var ok = Assert.IsType<OkObjectResult>(result);
        var items = JsonSerializer.SerializeToElement(ok.Value).GetProperty("items").EnumerateArray();
        return items.Count(item => item.GetProperty("provider").GetString() == provider);
    }

    [Fact]
    public async Task Get_ReadsAProviderTableOncePerCacheWindowAcrossRequests()
    {
        var provider = new CountingProvider("some-live-provider", models: 300);
        var controller = Controller(provider);

        var first = await controller.Get(Ct);
        var second = await controller.Get(Ct);

        Assert.Equal(300, RowsOf(first, "some-live-provider"));
        Assert.Equal(300, RowsOf(second, "some-live-provider"));
        Assert.Equal(1, provider.TableReads);
    }
}

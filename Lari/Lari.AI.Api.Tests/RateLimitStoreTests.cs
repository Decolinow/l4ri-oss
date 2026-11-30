using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Threading.RateLimiting;
using Lari.AI.Distribution.Redis.RateLimiting;
using Lari.AI.Api.DependencyInjection;
using Lari.AI.Extensions.Web;
using Lari.AI.Extensions.Web.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>
/// <c>Lari:RateLimiting:Store</c>: <c>process</c> is the default, <c>redis</c> needs Redis, and a registered
/// <see cref="ILariRateLimiterFactory"/> is what the rate-limit policies of the host ask for the limiter of every partition (once per
/// request, through the asynchronous path the middleware uses).
/// </summary>
public sealed class RateLimitStoreTests
{
    /// <summary>
    /// Builds the real Redis limiter over a fake Redis call, so the test sees exactly how the middleware drives the limiter: how many Redis
    /// calls a request makes, and what a refusal looks like in the response.
    /// </summary>
    private sealed class FakeRedisFactory : ILariRateLimiterFactory
    {
        public ConcurrentDictionary<string, int> Calls { get; } = new();
        public volatile bool Refuse;

        public RateLimiter Create(string policyName, string partitionKey, int permitLimit, TimeSpan window, int segmentsPerWindow)
            => new RedisSlidingWindowRateLimiter(
                (_, _) =>
                {
                    Calls.AddOrUpdate(policyName, 1, (_, count) => count + 1);
                    return Task.FromResult(new RedisRateLimitDecision(!Refuse, Refuse ? TimeSpan.FromSeconds(7) : TimeSpan.Zero));
                },
                policyName, permitLimit, window, segmentsPerWindow);
    }

    [Fact]
    public async Task ARegisteredFactory_LimitsTheRunsPolicy_AndEachRequestMakesOneCall()
    {
        var fake = new FakeRedisFactory();
        await using var factory = new CoreApiFactory
        {
            TestServiceConfiguration = services => services.AddSingleton<ILariRateLimiterFactory>(fake)
        };
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var runs = LariRateLimitPolicyNames.RunsPolicy;
        var before = fake.Calls.GetValueOrDefault(runs);

        for (var attempt = 0; attempt < 3; attempt++)
        {
            using var response = await tenant.Client.PostAsJsonAsync(
                "/api/lari/runs", new { input = "invalid request avoids scheduling a model run" }, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }

        // The middleware tries the synchronous path first and then the asynchronous one: the request is counted once, not twice.
        Assert.Equal(before + 3, fake.Calls.GetValueOrDefault(runs));
    }

    [Fact]
    public async Task ARefusingFactory_Gives429WithTheRetryAfterOfItsLease()
    {
        var fake = new FakeRedisFactory();
        await using var factory = new CoreApiFactory
        {
            TestServiceConfiguration = services => services.AddSingleton<ILariRateLimiterFactory>(fake)
        };
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        fake.Refuse = true;

        using var response = await tenant.Client.PostAsJsonAsync(
            "/api/lari/runs", new { input = "invalid request avoids scheduling a model run" }, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(7), response.Headers.RetryAfter?.Delta);
    }

    [Fact]
    public async Task StoreRedisWithRedisUnreachable_StillAnswersEveryRequestFromTheProcessLocalLimiter()
    {
        // Redis does not answer (the host name does not exist): the limiter's call fails or times out, so the process-local limiter judges.
        await using var factory = new CoreApiFactory
        {
            Settings = new Dictionary<string, string?>
            {
                ["Lari:RateLimiting:Store"] = "redis",
                ["Lari:RateLimiting:Runs:PermitPerMinute"] = "2",
                ["ConnectionStrings:Redis"] = "redis.invalid:6379,abortConnect=false"
            }
        };
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var statuses = new List<HttpStatusCode>();

        for (var attempt = 0; attempt < 4; attempt++)
        {
            using var response = await tenant.Client.PostAsJsonAsync(
                "/api/lari/runs", new { input = "invalid request avoids scheduling a model run" }, TestContext.Current.CancellationToken);
            statuses.Add(response.StatusCode);
        }

        Assert.DoesNotContain(HttpStatusCode.InternalServerError, statuses);
        Assert.Equal(2, statuses.Count(status => status == HttpStatusCode.BadRequest));
        Assert.Equal(2, statuses.Count(status => status == HttpStatusCode.TooManyRequests));
    }

    [Fact]
    public async Task WithoutAFactory_TheProcessLocalLimitersStillApply()
    {
        await using var factory = new CoreApiFactory { Settings = new Dictionary<string, string?> { ["Lari:RateLimiting:Runs:PermitPerMinute"] = "2" } };
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var statuses = new List<HttpStatusCode>();

        for (var attempt = 0; attempt < 4; attempt++)
        {
            using var response = await tenant.Client.PostAsJsonAsync(
                "/api/lari/runs", new { input = "invalid request avoids scheduling a model run" }, TestContext.Current.CancellationToken);
            statuses.Add(response.StatusCode);
        }

        Assert.Equal(2, statuses.Count(status => status == HttpStatusCode.BadRequest));
        Assert.Equal(2, statuses.Count(status => status == HttpStatusCode.TooManyRequests));
    }
}

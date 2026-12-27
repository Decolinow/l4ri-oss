using System.Globalization;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Extensions.Web;
using Lari.AI.Extensions.Web.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Registers the rate-limit policies required by LARI's generic HTTP endpoints.
/// Hosts can add edition-specific policies through the <c>configureAdditionalPolicies</c> callback of the overloads.
/// </summary>
public static class LariRateLimitingExtensions
{
    /// <summary>Fallback Retry-After value in seconds when the lease has no metadata.</summary>
    private const int DefaultRetryAfterSeconds = 60;

    private const string Unlimited = "unlimited";

    private static readonly TimeSpan OneMinute = TimeSpan.FromMinutes(1);

    private const int SlidingSegments = 4;

    /// <summary>
    /// The partition of one request: the limiter of <paramref name="partitionKey"/> in <paramref name="policy"/>. With an
    /// <see cref="ILariRateLimiterFactory"/> registered (the Redis store) the factory builds the limiter; otherwise the limiter is the
    /// built-in process-local one: a fixed window for one segment, a sliding window for several.
    /// </summary>
    private static RateLimitPartition<string> PartitionOf(
        HttpContext httpContext, LariRateLimitingOptions limits, string policy, string partitionKey, int permits, int segments)
    {
        if (!limits.Enabled)
        {
            return RateLimitPartition.GetNoLimiter(Unlimited);
        }

        var factory = httpContext.RequestServices.GetService<ILariRateLimiterFactory>();
        if (factory is not null)
        {
            return RateLimitPartition.Get(partitionKey, key => factory.Create(policy, key, permits, OneMinute, segments));
        }

        return segments <= 1
            ? RateLimitPartition.GetFixedWindowLimiter(
                partitionKey,
                _ => new FixedWindowRateLimiterOptions { PermitLimit = permits, Window = OneMinute, QueueLimit = 0 })
            : RateLimitPartition.GetSlidingWindowLimiter(
                partitionKey,
                _ => new SlidingWindowRateLimiterOptions
                {
                    PermitLimit = permits,
                    Window = OneMinute,
                    SegmentsPerWindow = segments,
                    QueueLimit = 0
                });
    }

    /// <summary>
    /// Registers the policies with the built-in default limits (<see cref="LariRateLimitingOptions"/> defaults, limits enabled, no configuration read).
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configureAdditionalPolicies">Optional callback to add edition-specific policies to the same <see cref="RateLimiterOptions"/>; it runs after the LARI policies.</param>
    /// <returns>The same <paramref name="services"/>.</returns>
    public static IServiceCollection AddLariCoreRateLimiting(
        this IServiceCollection services,
        Action<RateLimiterOptions>? configureAdditionalPolicies = null)
        => services.AddLariCoreRateLimiting(new LariRateLimitingOptions(), configureAdditionalPolicies);

    /// <summary>
    /// Same policies with the limits read from <c>Lari:RateLimiting:*</c> (see <see cref="LariRateLimitingOptions"/>), validated
    /// when the host starts. With <c>Enabled=false</c> the policies stay registered (endpoints name them) but admit every request.
    /// </summary>
    public static IServiceCollection AddLariCoreRateLimiting(
        this IServiceCollection services,
        IConfiguration configuration,
        Action<RateLimiterOptions>? configureAdditionalPolicies = null)
        => services.AddLariCoreRateLimiting(LariRateLimitingOptions.FromConfiguration(configuration), configureAdditionalPolicies);

    /// <summary>
    /// Same policies with already built <paramref name="limits"/> (registered as a singleton). Rejected requests answer 429 with a
    /// <c>Retry-After</c> header in seconds (the lease value, at least 1; 60 when the lease has none).
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="limits">The limits and store to apply.</param>
    /// <param name="configureAdditionalPolicies">Optional callback to add edition-specific policies to the same <see cref="RateLimiterOptions"/>.</param>
    /// <returns>The same <paramref name="services"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="limits"/> is null.</exception>
    public static IServiceCollection AddLariCoreRateLimiting(
        this IServiceCollection services,
        LariRateLimitingOptions limits,
        Action<RateLimiterOptions>? configureAdditionalPolicies = null)
    {
        ArgumentNullException.ThrowIfNull(limits);
        services.AddSingleton(limits);
        services.AddSingleton(provider => new LariLoginIdentifierLimiter(limits, provider.GetService<ILariRateLimiterFactory>()));
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = (context, _) =>
            {
                var seconds = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter)
                    ? Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds))
                    : DefaultRetryAfterSeconds;
                context.HttpContext.Response.Headers.RetryAfter =
                    seconds.ToString(CultureInfo.InvariantCulture);
                return ValueTask.CompletedTask;
            };

            options.AddPolicy(LariRateLimitPolicyNames.AuthPolicy, httpContext => PartitionOf(
                httpContext, limits, LariRateLimitPolicyNames.AuthPolicy,
                httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown", limits.AuthPermitPerMinute, segments: 1));

            options.AddPolicy(LariRateLimitPolicyNames.RunsPolicy, httpContext => PartitionOf(
                httpContext, limits, LariRateLimitPolicyNames.RunsPolicy,
                TenantUserPartitionKey(httpContext), limits.RunsPermitPerMinute, SlidingSegments));

            options.AddPolicy(LariRateLimitPolicyNames.FileUploadPolicy, httpContext => PartitionOf(
                httpContext, limits, LariRateLimitPolicyNames.FileUploadPolicy,
                TenantUserPartitionKey(httpContext), 10, SlidingSegments));

            options.AddPolicy(LariRateLimitPolicyNames.MediaUploadPolicy, httpContext => PartitionOf(
                httpContext, limits, LariRateLimitPolicyNames.MediaUploadPolicy,
                TenantUserPartitionKey(httpContext), 10, SlidingSegments));

            options.AddPolicy(LariRateLimitPolicyNames.RagDescriptionPolicy, httpContext => PartitionOf(
                httpContext, limits, LariRateLimitPolicyNames.RagDescriptionPolicy,
                TenantUserPartitionKey(httpContext), 5, SlidingSegments));

            options.AddPolicy(LariRateLimitPolicyNames.MemoryGraphPolicy, httpContext => PartitionOf(
                httpContext, limits, LariRateLimitPolicyNames.MemoryGraphPolicy,
                TenantUserPartitionKey(httpContext), limits.MemoryGraphPermitPerMinute, SlidingSegments));

            options.AddPolicy(LariRateLimitPolicyNames.MemoryGraphWritePolicy, httpContext => PartitionOf(
                httpContext, limits, LariRateLimitPolicyNames.MemoryGraphWritePolicy,
                TenantUserPartitionKey(httpContext), limits.MemoryGraphWritePermitPerMinute, SlidingSegments));

            configureAdditionalPolicies?.Invoke(options);
        });

        return services;
    }

    private static string TenantUserPartitionKey(HttpContext httpContext)
        => $"{TenantPartitionKey(httpContext)}:{httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown-user"}";

    private static string TenantPartitionKey(HttpContext httpContext)
        => httpContext.User.FindFirstValue(LariClaimTypes.TenantId) ?? "unknown-tenant";
}

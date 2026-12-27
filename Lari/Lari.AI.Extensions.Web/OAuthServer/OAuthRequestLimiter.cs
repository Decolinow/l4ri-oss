using System.Threading.RateLimiting;
using Lari.AI.Extensions.Web.RateLimiting;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.Extensions.Web.OAuthServer;

// Per-address limits of the public routes, counted through the host's distributed limiter when it has one.
internal sealed class OAuthRequestLimiter : IDisposable
{
    internal const int PagePermitPerMinute = 30;
    internal const int TokenPermitPerMinute = 60;

    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly PartitionedRateLimiter<(string Policy, string Address)> _limiter;

    public OAuthRequestLimiter(IServiceProvider services)
    {
        var factory = services.GetService<ILariRateLimiterFactory>();
        var enabled = services.GetService<LariRateLimitingOptions>()?.Enabled ?? true;
        _limiter = PartitionedRateLimiter.Create<(string Policy, string Address), string>(request =>
        {
            var key = $"{request.Policy}:{request.Address}";
            if (!enabled)
            {
                return RateLimitPartition.GetNoLimiter("unlimited");
            }

            var permits = request.Policy == "token" ? TokenPermitPerMinute : PagePermitPerMinute;
            return factory is not null
                ? RateLimitPartition.Get(key, partition => factory.Create("lari-oauth-" + request.Policy, partition, permits, Window, 1))
                : RateLimitPartition.GetFixedWindowLimiter(
                    key,
                    _ => new FixedWindowRateLimiterOptions { PermitLimit = permits, Window = Window, QueueLimit = 0 });
        });
    }

    public async ValueTask<bool> TryAcquireAsync(string policy, HttpContext context)
    {
        using var lease = await _limiter.AcquireAsync(
            (policy, context.Connection.RemoteIpAddress?.ToString() ?? "unknown"), 1, context.RequestAborted);
        return lease.IsAcquired;
    }

    public void Dispose() => _limiter.Dispose();
}

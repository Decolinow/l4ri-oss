using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;

namespace Lari.AI.Extensions.Web.RateLimiting;

/// <summary>
/// The second limit of the password sign-in: per tenant and typed identifier, from any address. The identifier is in the body, so
/// the sign-in action asks this limiter itself instead of a rate-limit policy. The partition key is a hash, so a shared store does
/// not hold email addresses.
/// </summary>
internal sealed class LariLoginIdentifierLimiter : IAsyncDisposable, IDisposable
{
    internal const string PolicyName = "lari-auth-identifier";
    internal static readonly TimeSpan Window = TimeSpan.FromMinutes(15);

    private readonly PartitionedRateLimiter<string> _limiter;

    public LariLoginIdentifierLimiter(LariRateLimitingOptions limits, ILariRateLimiterFactory? factory = null)
    {
        _limiter = PartitionedRateLimiter.Create<string, string>(partition =>
        {
            if (!limits.Enabled)
            {
                return RateLimitPartition.GetNoLimiter("unlimited");
            }

            return factory is not null
                ? RateLimitPartition.Get(partition, key => factory.Create(PolicyName, key, limits.AuthPermitPerIdentifier, Window, 1))
                : RateLimitPartition.GetFixedWindowLimiter(
                    partition,
                    _ => new FixedWindowRateLimiterOptions { PermitLimit = limits.AuthPermitPerIdentifier, Window = Window, QueueLimit = 0 });
        });
    }

    /// <summary>Counts one sign-in of <paramref name="identifier"/>; a lease that is not acquired refuses it.</summary>
    public ValueTask<RateLimitLease> AcquireAsync(string tenantId, string identifier, CancellationToken cancellationToken)
    {
        var normalized = $"{tenantId}\n{(identifier ?? string.Empty).Trim().ToLowerInvariant()}";
        var partition = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
        return _limiter.AcquireAsync(partition, 1, cancellationToken);
    }

    public void Dispose() => _limiter.Dispose();

    public ValueTask DisposeAsync() => _limiter.DisposeAsync();
}

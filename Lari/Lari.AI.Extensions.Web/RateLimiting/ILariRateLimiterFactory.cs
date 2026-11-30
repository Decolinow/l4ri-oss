using System.Threading.RateLimiting;

namespace Lari.AI.Extensions.Web.RateLimiting;

/// <summary>
/// Builds the limiter of one partition of a LARI rate-limit policy, so a host can keep the windows somewhere other than the process
/// (the reference host keeps them in Redis, so a limit holds across replicas, with <c>Lari:RateLimiting:Store=redis</c>). When the host
/// registers one, <c>AddLariCoreRateLimiting</c> asks it for the limiter of every partition instead of creating the built-in
/// process-local ones; the partition keys, the limits and the rejection response are unchanged. The factory is resolved per request from
/// <c>HttpContext.RequestServices</c>, so a host that does not register one pays nothing. The limiter it returns is cached per
/// partition by the framework and disposed when it has been idle (<see cref="RateLimiter.IdleDuration"/>).
/// </summary>
public interface ILariRateLimiterFactory
{
    /// <summary>Creates the limiter of the partition <paramref name="partitionKey"/> of the policy <paramref name="policyName"/>.</summary>
    /// <param name="policyName">The policy (see <see cref="LariRateLimitPolicyNames"/>).</param>
    /// <param name="partitionKey">What the limit is per: tenant and user, or the client address.</param>
    /// <param name="permitLimit">Permits per window.</param>
    /// <param name="window">The length of the window.</param>
    /// <param name="segmentsPerWindow">The number of segments the window slides by; 1 is a fixed window.</param>
    RateLimiter Create(string policyName, string partitionKey, int permitLimit, TimeSpan window, int segmentsPerWindow);
}

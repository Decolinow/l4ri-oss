using System.Security.Claims;

namespace Lari.AI.Core.Identity.Domain;

/// <summary>
/// The permission ceiling of a run: the permissions its caller held on the request that started it, when that request was narrowed to
/// less than the access stored for the user (a personal access token). <c>null</c> means no ceiling: tool calls are authorized with the
/// user's stored access alone. An empty list is a ceiling that allows no permission.
/// </summary>
public static class PermissionCeilings
{
    /// <summary>
    /// The ceiling of a request: the <c>lari:permission</c> claims of a personal access token, or null for any other principal,
    /// which is not narrowed.
    /// </summary>
    public static IReadOnlyList<string>? FromPrincipal(ClaimsPrincipal user)
    {
        ArgumentNullException.ThrowIfNull(user);
        return user.HasClaim(LariClaimTypes.AuthMethod, LariClaimTypes.AuthMethodPersonalToken)
            ? user.FindAll(LariClaimTypes.Permission)
                .Select(claim => claim.Value.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray()
            : null;
    }

    /// <summary>The narrower of two ceilings: what both allow. A null side does not narrow, so the result is never wider than either.</summary>
    public static IReadOnlyList<string>? Narrow(IReadOnlyList<string>? first, IReadOnlyList<string>? second)
        => first is null ? second
            : second is null ? first
            : first.Intersect(second, StringComparer.OrdinalIgnoreCase).ToArray();
}

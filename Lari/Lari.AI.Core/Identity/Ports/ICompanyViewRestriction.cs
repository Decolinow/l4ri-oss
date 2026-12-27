namespace Lari.AI.Core.Identity.Ports;

/// <summary>
/// Tells whether a caller may only see their own part of the company: no company caps or totals and nobody else's runs. A host
/// with scopes (brands) implements it; without an implementation nobody is restricted. It narrows what is shown, never what a
/// limit enforces.
/// </summary>
public interface ICompanyViewRestriction
{
    /// <summary>True when the person is limited to a part of the company.</summary>
    ValueTask<bool> IsRestrictedAsync(string tenantId, string userId, CancellationToken cancellationToken = default);
}

/// <summary>Asks the registered <see cref="ICompanyViewRestriction"/>s about a caller.</summary>
public static class CompanyViewRestriction
{
    /// <summary>
    /// True when any rule restricts the caller. A caller who cannot be named is restricted while there is a rule, and a rule that
    /// fails fails the request, so nothing is shown by mistake.
    /// </summary>
    public static async ValueTask<bool> AppliesAsync(
        IEnumerable<ICompanyViewRestriction>? rules, string? tenantId, string? userId, CancellationToken cancellationToken = default)
    {
        foreach (var rule in rules ?? [])
        {
            if (string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(userId)
                || await rule.IsRestrictedAsync(tenantId, userId, cancellationToken).ConfigureAwait(false))
            {
                return true;
            }
        }

        return false;
    }
}

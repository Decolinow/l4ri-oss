using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.Samples.Common;

/// <summary>
/// Seeds the users of a sample. A sample has no sign-in, so it stores the account and the membership directly (no password: nobody can sign
/// in with them). Access comes from <c>profileIds</c> (built-in ids such as <c>viewer</c>) and from <c>permissions</c>, which are put in one
/// custom profile named after the user, so a sample can say "this user may run tools" without a built-in profile.
/// </summary>
public static class SampleAccess
{
    /// <summary>Stores the account and the tenant membership of one sample user (see the type summary for how access is given).</summary>
    public static async Task SeedUserAsync(
        IServiceProvider provider,
        string userId,
        string email,
        string displayName,
        IEnumerable<string>? profileIds = null,
        IEnumerable<string>? permissions = null,
        string tenantId = SampleHostDefaults.TenantId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var now = DateTimeOffset.UnixEpoch;
        var ids = (profileIds ?? []).Select(AccessProfileRules.NormalizeId).ToList();
        var granted = AccessProfileRules.NormalizePermissions(permissions);
        if (granted.Count > 0)
        {
            var name = $"{displayName} access";
            var created = await provider.GetRequiredService<IAccessProfileStore>().CreateAsync(
                new AccessProfile(
                    AccessProfileRules.NewCustomId(),
                    tenantId.Trim().ToLowerInvariant(),
                    name,
                    AccessProfileRules.NameKey(name),
                    string.Empty,
                    granted,
                    BuiltIn: false,
                    Version: 1,
                    now,
                    "sample",
                    now,
                    "sample"),
                cancellationToken).ConfigureAwait(false);
            ids.Add(created.Profile!.Id);
        }

        await provider.GetRequiredService<IUserAccessStore>().UpsertAsync(
            new UserAccessAccount(
                new UserAccessProfile(userId, tenantId, email, displayName, [], [], true, now, now),
                string.Empty,
                string.Empty,
                1),
            cancellationToken).ConfigureAwait(false);
        await provider.GetRequiredService<ITenantMembershipStore>().UpsertAsync(
            new TenantMembership(userId, tenantId, [], [], true, now, now) { ProfileIds = ids },
            cancellationToken).ConfigureAwait(false);
    }
}

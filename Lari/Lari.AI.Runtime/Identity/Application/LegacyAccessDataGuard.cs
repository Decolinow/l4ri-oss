using Lari.AI.Core.Identity.Ports;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Identity.Application;

/// <summary>
/// Startup guard against access data from before access profiles (memberships and settings that carry roles or permissions but no
/// profile ids). There is no migration: the data must be recreated, or the installation made clean. The check stops the start with a
/// message that says so. <c>Lari:Access:AllowLegacyData=true</c> lets the host start anyway and logs a critical warning; those users
/// then hold no access until an administrator assigns profiles.
/// </summary>
public static class LegacyAccessDataGuard
{
    /// <summary>The configuration key of the escape hatch.</summary>
    public const string AllowKey = "Lari:Access:AllowLegacyData";

    /// <summary>Throws <see cref="InvalidOperationException"/> when legacy access data exists and it is not allowed; does nothing for a store without a probe.</summary>
    public static async Task EnsureNoneAsync(IServiceProvider services, IConfiguration configuration, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        var probe = services.GetService<ILegacyAccessDataProbe>();
        if (probe is null)
        {
            return;
        }

        var findings = await probe.FindAsync(cancellationToken).ConfigureAwait(false);
        if (findings.IsEmpty)
        {
            return;
        }

        var detail = $"{findings.Memberships} membership(s) with roles or permissions and no access profile, and {findings.Settings} settings record(s) with default roles or permissions and no default profile";
        if (bool.TryParse(configuration[AllowKey]?.Trim(), out var allowed) && allowed)
        {
            services.GetService<ILoggerFactory>()?.CreateLogger("Lari.AI.Runtime.Identity.LegacyAccessData").LogCritical(
                "Legacy access data found ({Detail}) and {Key} is true: the host starts, but those users hold no access and the registration defaults are the built-in ones until an administrator assigns access profiles.",
                detail,
                AllowKey);
            return;
        }

        throw new InvalidOperationException(
            $"The store holds access data from before access profiles ({detail}). It is not migrated: recreate that data (users, memberships and settings) with access profiles, or install on a clean store. "
            + $"To start anyway, with those users holding no access, set {AllowKey}=true (a critical warning is logged).");
    }
}

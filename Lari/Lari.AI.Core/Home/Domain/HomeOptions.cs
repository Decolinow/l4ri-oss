namespace Lari.AI.Core.Home.Domain;

/// <summary>The settings of the installation for the home.</summary>
public sealed class HomeOptions
{
    /// <summary>The configuration section.</summary>
    public const string SectionName = "Home";

    /// <summary>The limits of a tenant that has not saved its own.</summary>
    public HomeLimits DefaultLimits { get; set; } = new();

    /// <summary>How long a "yes" to a medium risk action stays valid, for that action only.</summary>
    public TimeSpan ConfirmationLifetime { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How often the health of the home is checked.</summary>
    public TimeSpan HealthCheckInterval { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>The time within which a repeatable action is sent once more after a failure.</summary>
    public TimeSpan RetryWindow { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>How long audit records are kept.</summary>
    public TimeSpan AuditRetention { get; set; } = TimeSpan.FromDays(180);

    /// <summary>
    /// Networks no home may be in, in CIDR form: those of the cluster the host runs in (pods and services), which are private
    /// ranges like a home network and would otherwise be accepted.
    /// </summary>
    public IList<string> BlockedNetworks { get; set; } = [];

    /// <summary>
    /// Host names of the cluster that may be a home anyway, written in full (a demonstration service). Loopback, link-local and
    /// metadata addresses stay refused.
    /// </summary>
    public IList<string> AllowedClusterHosts { get; set; } = [];

    /// <summary>
    /// The only private address and port the installation's network rule lets the host reach, as <c>ip:port</c> (<c>*:port</c>
    /// for any private address on that port). The screen warns about an address outside it. Empty when no rule limits the host.
    /// </summary>
    public string? NetworkAllowedAddress { get; set; }

    /// <summary>The longest entity or area name shown to an agent.</summary>
    public int NameMaxLength { get; set; } = 60;
}

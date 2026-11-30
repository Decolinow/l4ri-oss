namespace Lari.AI.Core.Identity.Ports;

/// <summary>
/// What a persistent store holds from the time access was granted by roles and permissions instead of access profiles: memberships that
/// carry roles or non-host-level permissions and no profile ids, and tenant settings that carry default roles or permissions and no
/// default profile ids. Nothing migrates that data (the model has no released version that needs it), so a host that finds it stops at
/// start instead of silently giving those users no access, or the registration defaults a different meaning.
/// </summary>
public sealed record LegacyAccessDataFindings(int Memberships, int Settings)
{
    /// <summary>The findings of an installation with no legacy data.</summary>
    public static LegacyAccessDataFindings None { get; } = new(0, 0);

    /// <summary>True when no legacy memberships and no legacy settings were found.</summary>
    public bool IsEmpty => Memberships == 0 && Settings == 0;
}

/// <summary>Looks for access data written in the roles-and-permissions shape (see <see cref="LegacyAccessDataFindings"/>). Implemented by the Mongo and PostgreSQL adapters; the in-memory provider has none.</summary>
public interface ILegacyAccessDataProbe
{
    /// <summary>Looks for access data written by an earlier model and returns what it found.</summary>
    ValueTask<LegacyAccessDataFindings> FindAsync(CancellationToken cancellationToken = default);
}

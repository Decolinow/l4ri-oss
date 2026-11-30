using Lari.AI.Core.Status.Domain;

namespace Lari.AI.Core.Status.Ports;

/// <summary>
/// A part of the system status that lives next to the knowledge it reports (a store count, an options instance, a directory).
/// The status service runs every contributor in parallel with a timeout; a contributor that throws or does not answer in time
/// becomes an "unavailable" entry and never fails the call. A contributor must return names, counts and times only, never a
/// secret, a connection string or a URL with credentials.
/// </summary>
public interface ISystemStatusContributor
{
    /// <summary>The key the section is placed under in the answer (<c>approvals</c>, <c>retention</c>, <c>limits</c>, <c>backup</c>).</summary>
    string Key { get; }

    /// <summary>Whether the section is tenant data (shown to any administrator) or host data (platform permission only).</summary>
    StatusScope Scope { get; }

    /// <summary>Collects the section of the system status this contributor provides.</summary>
    ValueTask<StatusSection> CollectAsync(StatusContext context, CancellationToken cancellationToken);
}

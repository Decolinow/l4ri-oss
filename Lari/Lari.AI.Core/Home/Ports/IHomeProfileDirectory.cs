using Lari.AI.Core.Home.Domain;

namespace Lari.AI.Core.Home.Ports;

/// <summary>Says which profile a person has in the home. A host with household profiles registers one.</summary>
public interface IHomeProfileDirectory
{
    /// <summary>The profile of the user; <see cref="HomeProfile.Guest"/> for someone who has none.</summary>
    ValueTask<HomeProfile> ProfileOfAsync(string tenantId, string userId, CancellationToken cancellationToken = default);
}

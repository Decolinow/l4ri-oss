using Lari.AI.Core.Identity;
using Lari.AI.Core.Identity.Ports;

namespace Lari.AI.Core.BackgroundActions.Domain;

/// <summary>Copies the display names of the people behind an action into it, for a store to keep.</summary>
public static class BackgroundActionNames
{
    /// <summary>The action with the missing names of its requester and decider filled; an account that cannot be read adds none.</summary>
    public static async ValueTask<BackgroundAction> WithActorNamesAsync(
        this BackgroundAction action, IUserAccessStore? users, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        return action with
        {
            UserName = action.UserName
                ?? await ActorDisplayName.ResolveAsync(users, action.TenantId, action.UserId, cancellationToken).ConfigureAwait(false),
            DecidedByName = action.DecidedByName
                ?? await ActorDisplayName.ResolveAsync(users, action.TenantId, action.DecidedBy, cancellationToken).ConfigureAwait(false)
        };
    }
}

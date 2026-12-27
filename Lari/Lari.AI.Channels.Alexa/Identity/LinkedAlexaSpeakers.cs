using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Voice.Links;

namespace Lari.AI.Channels.Alexa;

/// <summary>The user a linked voice stands for, while that user is active. Any other voice is a visitor.</summary>
internal sealed class LinkedAlexaSpeakers(VoiceLinkService links, IUserAccessStore? users = null) : IAlexaSpeakerResolver
{
    public async ValueTask<AlexaSpeaker?> ResolveAsync(AlexaGrant grant, string personId, CancellationToken cancellationToken = default)
    {
        if (await links.FindAsync(grant.TenantId, personId, cancellationToken) is not { } link
            || (users is not null
                && await users.GetByIdAsync(grant.TenantId, link.UserId, cancellationToken) is not { Profile.IsActive: true }))
        {
            return null;
        }

        // A recognized voice is not a sign-in: it only narrows the person's stored access to running agents and ordinary tools.
        return new AlexaSpeaker(link.UserId, [LariPermissions.RunsExecute, LariPermissions.ToolsExecute]);
    }
}

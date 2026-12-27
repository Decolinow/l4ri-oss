using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.UserMedia.Domain;

namespace Lari.AI.Core.UserMedia.Ports;

/// <summary>
/// The media a run can use: what it was started with (the <c>mediaIds</c> of <c>POST api/lari/runs</c>), what earlier turns of its chat
/// session attached and what tools produced in that session for the same user, as references without bytes. A host tool that
/// needs the pixels asks here which ids belong to the run it serves, then opens the bytes with the media store using the run's
/// tenant and user: an id the model invents, or one of the user's items from another session, is not in this list.
/// A delegated child answers with the references of the run at the top of its delegation tree.
/// </summary>
public interface IRunMediaReferences
{
    /// <summary>The references of the run; empty when the run has none or does not exist for this tenant.</summary>
    /// <param name="tenantId">The tenant of the run.</param>
    /// <param name="runId">The run.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    Task<IReadOnlyList<MediaReference>> ListAsync(string tenantId, AgentRunId runId, CancellationToken cancellationToken = default);

    /// <summary>The reference with this id, or <c>null</c> when the run cannot use it.</summary>
    /// <param name="tenantId">The tenant of the run.</param>
    /// <param name="runId">The run.</param>
    /// <param name="mediaId">The media id to look for (exact match).</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    Task<MediaReference?> FindAsync(string tenantId, AgentRunId runId, string mediaId, CancellationToken cancellationToken = default);
}

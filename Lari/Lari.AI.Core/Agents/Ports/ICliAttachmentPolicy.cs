using Lari.AI.Core.Agents.Domain;

namespace Lari.AI.Core.Agents.Ports;

/// <summary>
/// Decides, when a run is created, whether the attachments of the request are acceptable for an external CLI agent, so the caller
/// gets a clear answer instead of a run that fails later. Size limits are enforced when the files are copied, because the size
/// is only known then.
/// </summary>
public interface ICliAttachmentPolicy
{
    /// <summary>
    /// Returns <c>null</c> when the attachments are allowed, or a short message that is safe to show to the caller.
    /// <paramref name="fileCount"/> counts the uploaded files; <paramref name="hasInlineContent"/> is true when the request
    /// carries file content inline instead of an uploaded file id.
    /// </summary>
    ValueTask<string?> CheckAsync(
        AgentDefinition agent, string tenantId, int fileCount, bool hasInlineContent, CancellationToken cancellationToken);
}

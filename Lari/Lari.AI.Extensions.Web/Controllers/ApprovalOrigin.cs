using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Tools.Domain;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// Why a call waits for approval: the start of the message that originated it, with secrets masked. A delegated run answers with the
/// message of its root run, and only when both runs act for the same user, so an approval never quotes someone else's message.
/// Callers must already be allowed to see the run.
/// </summary>
internal static class ApprovalOrigin
{
    public static async ValueTask<string?> ReadAsync(IRunStore runs, AgentRun run, CancellationToken cancellationToken)
    {
        var origin = run;
        if (run.RootRunId is { } rootId)
        {
            var root = await runs.GetAsync(rootId, run.TenantId, cancellationToken);
            if (root is null || !string.Equals(root.UserId, run.UserId, StringComparison.Ordinal)) return null;
            origin = root;
        }

        return string.IsNullOrWhiteSpace(origin.InputPreview) ? null : SensitiveText.RedactSecrets(origin.InputPreview);
    }
}

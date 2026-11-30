using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;

namespace Lari.AI.Runtime.Agents.Execution.Cli;

/// <summary>Checks the attachments of a run request against the attachment options of the selected CLI profile.</summary>
public sealed class CliAttachmentPolicy(CliAgentOptions options) : ICliAttachmentPolicy
{
    /// <inheritdoc />
    public ValueTask<string?> CheckAsync(
        AgentDefinition agent, string tenantId, int fileCount, bool hasInlineContent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(agent);
        if (agent.ExecutionKind is not (AgentExecutionKinds.ClaudeCode or AgentExecutionKinds.Codex or AgentExecutionKinds.OpenCode)
            || (fileCount == 0 && !hasInlineContent))
            return ValueTask.FromResult<string?>(null);

        if (hasInlineContent)
            return ValueTask.FromResult<string?>("This agent does not accept inline file content. Upload the file and attach it instead.");

        var profile = options.Profiles.FirstOrDefault(item =>
            item.Id == agent.ExecutionProfileId && item.TenantId.Equals(tenantId, StringComparison.Ordinal));
        // An unknown profile fails later with its own message; this check only speaks for profiles it knows.
        if (profile is null) return ValueTask.FromResult<string?>(null);
        if (!profile.Attachments.Enabled)
            return ValueTask.FromResult<string?>("This agent's execution profile does not accept attachments.");
        if (fileCount > profile.Attachments.MaxFiles)
            return ValueTask.FromResult<string?>($"This agent accepts at most {profile.Attachments.MaxFiles} attachment(s).");
        return ValueTask.FromResult<string?>(null);
    }
}

namespace Lari.AI.Core.Runs.Domain;

/// <summary>How a run is written for the history screen: the agent name snapshot, the input preview and the duration.</summary>
public static class RunLabels
{
    /// <summary>The agent name as stored on a run: trimmed and cut to <see cref="AgentRun.AgentNameMaxLength"/>; null when blank.</summary>
    public static string? ClipAgentName(string? name)
    {
        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return null;
        return trimmed.Length > AgentRun.AgentNameMaxLength ? trimmed[..AgentRun.AgentNameMaxLength] : trimmed;
    }

    /// <summary>
    /// The preview of a plain user message: white space runs collapsed to one space, trimmed, cut to <see cref="AgentRun.InputPreviewMaxLength"/>
    /// characters (never in the middle of a surrogate pair); null when nothing is left. The caller passes the plain text (the text of a
    /// message that was saved as a file is its notice, not the file).
    /// </summary>
    public static string? InputPreviewOf(string? plainInput)
    {
        plainInput = WithoutAttachmentManifest(plainInput);
        if (string.IsNullOrWhiteSpace(plainInput)) return null;
        var limit = AgentRun.InputPreviewMaxLength;
        // Only the head is normalised: a message can be megabytes long, and 4 x the limit always holds 200 characters of text.
        var head = plainInput.Length > limit * 4 ? plainInput[..(limit * 4)] : plainInput;
        var normalized = string.Join(' ', head.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (normalized.Length <= limit) return normalized.Length == 0 ? null : normalized;
        var cut = char.IsHighSurrogate(normalized[limit - 1]) ? limit - 1 : limit;
        return normalized[..cut];
    }

    /// <summary>
    /// What the person typed, without the manifest of attached files that the run puts before it; null when the manifest has
    /// no message after it.
    /// </summary>
    private static string? WithoutAttachmentManifest(string? input)
    {
        if (input is null || !input.StartsWith("--- ATTACHED FILES CONTEXT ---", StringComparison.Ordinal)) return input;
        // The marker is taken after the last file block: a file or the message may contain the same words.
        var files = input.LastIndexOf("--- END OF FILE ---", StringComparison.Ordinal);
        const string marker = "User Message:";
        var message = input.IndexOf(marker, Math.Max(files, 0), StringComparison.Ordinal);
        return message < 0 ? null : input[(message + marker.Length)..];
    }

    /// <summary>True when the checkpoint waits for an approval or holds a decision: the moment a run counts as having gone through an approval (<see cref="AgentRun.HadApproval"/>).</summary>
    public static bool IsApprovalCheckpoint(ToolCallCheckpoint? checkpoint)
        => checkpoint is { WaitingForApprovalCallId: not null } or { ApprovalGranted: not null };

    /// <summary>
    /// How long the run took: from <see cref="AgentRun.StartedAt"/> (the creation time when the run never recorded a start) to
    /// <see cref="AgentRun.CompletedAt"/>. Null while the run has not ended. The duration sort of the history uses this one definition,
    /// with runs that have no duration last.
    /// </summary>
    public static TimeSpan? DurationOf(AgentRun run)
        => run.CompletedAt is { } end ? end - (run.StartedAt ?? run.CreatedAt) : null;
}

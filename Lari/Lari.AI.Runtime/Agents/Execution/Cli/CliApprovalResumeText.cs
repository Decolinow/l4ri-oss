namespace Lari.AI.Runtime.Agents.Execution.Cli;

/// <summary>The prompt a CLI receives when its run continues after an approval decision.</summary>
public static class CliApprovalResumeText
{
    /// <summary>
    /// The prompt that tells the CLI the operation described by <paramref name="summary"/> was approved and has to be run again with the same arguments.
    /// </summary>
    public static string Approved(string summary) =>
        $"The request to {summary} has now been approved. Run that same operation again, with exactly the same arguments, and then continue with what you were doing.";

    /// <summary>
    /// The prompt that tells the CLI the operation was rejected and must not be repeated, with the reviewer's <paramref name="reason"/> when there is one.
    /// </summary>
    public static string Rejected(string summary, string? reason = null) =>
        $"The request to {summary} was rejected. Do not repeat it; continue without it."
        + (string.IsNullOrWhiteSpace(reason) ? string.Empty : $" Reviewer note: {reason.Trim()}");
}

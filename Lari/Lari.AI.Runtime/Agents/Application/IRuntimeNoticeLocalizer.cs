namespace Lari.AI.Runtime.Agents.Application;

/// <summary>
/// A message the runtime writes itself (not a model or a tool): the closing message of a run whose delegated approval a reviewer
/// rejected, the reason a run stopped at a limit, and the closing text of such a run when the model gave none.
/// </summary>
/// <param name="Code">Stable code of the message (see <see cref="RuntimeNoticeCodes"/>), independent of the language.</param>
/// <param name="DefaultText">The English text the runtime uses when no localizer is registered.</param>
/// <param name="Arguments">The values the text is built from (tool, agent, reviewer, reason, limit, calls, tools), as plain strings.</param>
public sealed record RuntimeNotice(string Code, string DefaultText, IReadOnlyDictionary<string, string> Arguments)
{
    /// <summary>
    /// The interface language of the user of the run (<c>pt-BR</c> or <c>en-US</c>), from their preferences; <see langword="null"/>
    /// when the runtime has no preferences store.
    /// </summary>
    public string? Language { get; init; }
}

/// <summary>
/// Lets a host write the messages of the runtime in the language of its users. Optional and additive: when none is registered the
/// runtime writes them in the language of the user of the run (Portuguese or English), and a localizer that returns <see langword="null"/> or white space for a code it does not know
/// keeps the English text for that code.
/// </summary>
public interface IRuntimeNoticeLocalizer
{
    /// <summary>The text to show for <paramref name="notice"/>, or <see langword="null"/> to keep <see cref="RuntimeNotice.DefaultText"/>.</summary>
    string? Localize(RuntimeNotice notice);
}

/// <summary>The stable codes of <see cref="RuntimeNotice"/>; the argument keys are listed per code.</summary>
public static class RuntimeNoticeCodes
{
    /// <summary>A reviewer rejected the approval of a tool call of a delegated specialist. Arguments: <c>tool</c>, <c>agent</c>, and when known <c>decidedBy</c>, <c>reason</c>.</summary>
    public const string DelegatedApprovalRejected = "delegated_approval_rejected";

    /// <summary>The cost ceiling was reached. Arguments: <c>limit</c>.</summary>
    public const string CostLimit = "cost_limit";

    /// <summary>The iteration limit of the whole run was reached. Arguments: <c>limit</c>.</summary>
    public const string RootIterationLimit = "root_iteration_limit";

    /// <summary>The iteration limit of one run was reached. Arguments: <c>limit</c>.</summary>
    public const string IterationLimit = "iteration_limit";

    /// <summary>The tool call limit of one run was reached. Arguments: <c>limit</c>.</summary>
    public const string ToolCallLimit = "tool_call_limit";

    /// <summary>The tool call limit of the whole run was reached. Arguments: <c>limit</c>.</summary>
    public const string RootToolCallLimit = "root_tool_call_limit";

    /// <summary>The agent issued the same tool call with the same arguments several times in a row and the run was ended. Arguments: <c>limit</c> (the number of identical calls).</summary>
    public const string RepeatedToolCall = "repeated_tool_call";

    /// <summary>
    /// The closing text of a run stopped at a limit whose closing model call gave none, when calls had changed data. Arguments:
    /// <c>reason</c> (the message of the limit, already localized) and <c>calls</c> (tool names with call ids).
    /// </summary>
    public const string LimitUnfinishedAfterChanges = "limit_unfinished_after_changes";

    /// <summary>The same closing text when tools completed and none changed data. Arguments: <c>reason</c>, <c>tools</c> (names with counts).</summary>
    public const string LimitUnfinishedAfterReads = "limit_unfinished_after_reads";

    /// <summary>The same closing text when no tool had completed. Arguments: <c>reason</c>.</summary>
    public const string LimitUnfinishedNothingDone = "limit_unfinished_nothing_done";
}

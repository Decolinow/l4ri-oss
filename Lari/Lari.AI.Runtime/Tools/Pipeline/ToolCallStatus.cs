namespace Lari.AI.Runtime.Tools.Pipeline;

/// <summary>The outcome of a pipeline stage.</summary>
public enum ToolCallStatus
{
    /// <summary>The call is prepared and may be invoked.</summary>
    Ready,
    /// <summary>The call ran and returned a result.</summary>
    Completed,
    /// <summary>The tool is not enabled for the agent or the run.</summary>
    NotVisible,
    /// <summary>The arguments are not valid for the tool.</summary>
    InvalidArguments,
    /// <summary>Authorization denied the call.</summary>
    Denied,
    /// <summary>The call needs the approval of a person.</summary>
    ApprovalRequired,
    /// <summary>A person rejected the call.</summary>
    ApprovalRejected,
    /// <summary>A limit refused the call.</summary>
    Limited,
    /// <summary>The call ran and failed.</summary>
    Failed
}

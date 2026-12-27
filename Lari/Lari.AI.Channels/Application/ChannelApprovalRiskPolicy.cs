using Lari.AI.Core.Tools.Domain;

namespace Lari.AI.Channels.Application;

/// <summary>How much proof approving a tool call over a channel takes.</summary>
public enum ChannelApprovalRisk
{
    /// <summary>The approve button or word is enough.</summary>
    Low,
    /// <summary>The approval is followed by a code from the approver's authenticator.</summary>
    Medium,
    /// <summary>Never decided over a channel, only in the console.</summary>
    High
}

/// <summary>
/// The class of a tool. A tool nobody classified is <see cref="ChannelApprovalRisk.High"/>, and no configuration lowers a tool the
/// runtime or the host marks as high.
/// </summary>
public static class ChannelApprovalRiskPolicy
{
    /// <summary>The class of <paramref name="tool"/> under <paramref name="options"/>.</summary>
    public static ChannelApprovalRisk Classify(ToolDescriptor tool, ChannelApprovalOptions options)
    {
        ArgumentNullException.ThrowIfNull(tool);
        ArgumentNullException.ThrowIfNull(options);
        if (tool.Risk is ToolRisk.Destructive or ToolRisk.Privileged
            || tool.ApprovalRequirement is not null
            || tool.HideApprovalArguments
            || options.HighRiskTools.Contains(tool.Name, StringComparer.Ordinal))
        {
            return ChannelApprovalRisk.High;
        }

        return options.ToolRisks.TryGetValue(tool.Name, out var risk) && Enum.IsDefined(risk) ? risk : ChannelApprovalRisk.High;
    }
}

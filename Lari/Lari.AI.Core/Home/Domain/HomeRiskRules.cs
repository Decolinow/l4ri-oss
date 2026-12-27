using Lari.AI.Core.Tools.Domain;

namespace Lari.AI.Core.Home.Domain;

/// <summary>What follows from the risk class of a home action.</summary>
public static class HomeRiskRules
{
    /// <summary>What has to happen before an action of this class runs. It does not depend on who is at home.</summary>
    public static HomeConfirmation ConfirmationFor(HomeRiskClass risk) => risk switch
    {
        HomeRiskClass.Read or HomeRiskClass.Low => HomeConfirmation.None,
        HomeRiskClass.Medium => HomeConfirmation.UserConfirmation,
        _ => HomeConfirmation.ConsoleApproval
    };

    /// <summary>The risk of the tool that runs actions of this class.</summary>
    public static ToolRisk ToolRiskFor(HomeRiskClass risk) => risk switch
    {
        HomeRiskClass.Read => ToolRisk.ReadOnly,
        HomeRiskClass.Low or HomeRiskClass.Medium => ToolRisk.Write,
        _ => ToolRisk.Privileged
    };

    /// <summary>The tool that runs actions of this class; <see cref="HomeToolNames.GetState"/> for reading.</summary>
    public static string ToolFor(HomeRiskClass risk) => risk switch
    {
        HomeRiskClass.Read => HomeToolNames.GetState,
        HomeRiskClass.Low => HomeToolNames.ActLow,
        HomeRiskClass.Medium => HomeToolNames.ActMedium,
        _ => HomeToolNames.ActHigh
    };

    /// <summary>The class after what an administrator set for the entity: it can only go up.</summary>
    public static HomeRiskClass Raise(HomeRiskClass classified, HomeRiskClass? raisedTo)
        => raisedTo is { } raised && raised > classified ? raised : classified;

    /// <summary>
    /// <see cref="Raise"/>, with the one way down: an ordinary switch of medium risk that an administrator marked low is low.
    /// </summary>
    public static HomeRiskClass Apply(string domain, HomeRiskClass classified, HomeRiskClass? marked)
        => marked == HomeRiskClass.Low && classified == HomeRiskClass.Medium
            && string.Equals(domain, "switch", StringComparison.OrdinalIgnoreCase)
            ? HomeRiskClass.Low
            : Raise(classified, marked);
}

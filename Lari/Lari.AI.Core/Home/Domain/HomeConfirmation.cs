namespace Lari.AI.Core.Home.Domain;

/// <summary>What has to happen before an action of a risk class runs.</summary>
public enum HomeConfirmation
{
    /// <summary>Nothing: the action runs at once.</summary>
    None,
    /// <summary>The user says or types "yes" after hearing the action with its values.</summary>
    UserConfirmation,
    /// <summary>An approval in the console. A voice input never gives it.</summary>
    ConsoleApproval
}

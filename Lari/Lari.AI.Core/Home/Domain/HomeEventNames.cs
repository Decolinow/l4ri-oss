namespace Lari.AI.Core.Home.Domain;

/// <summary>The names of the events of the home.</summary>
public static class HomeEventNames
{
    /// <summary>A home was connected.</summary>
    public const string Connected = "home.connected";
    /// <summary>A list of granted entities changed.</summary>
    public const string GrantChanged = "home.grant_changed";
    /// <summary>An action ran.</summary>
    public const string Action = "home.action";
    /// <summary>An action was refused.</summary>
    public const string ActionRefused = "home.action_refused";
    /// <summary>The home stopped answering.</summary>
    public const string Offline = "home.offline";
}

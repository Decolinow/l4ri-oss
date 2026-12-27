namespace Lari.AI.Core.Home.Domain;

/// <summary>The names of the home tools.</summary>
public static class HomeToolNames
{
    /// <summary>Lists the entities the user may use.</summary>
    public const string ListEntities = "home.list_entities";
    /// <summary>Reads the state of one entity.</summary>
    public const string GetState = "home.get_state";
    /// <summary>Acts on an entity with a <see cref="HomeRiskClass.Low"/> action.</summary>
    public const string ActLow = "home.act_low";
    /// <summary>Acts on an entity with a <see cref="HomeRiskClass.Medium"/> action.</summary>
    public const string ActMedium = "home.act_medium";
    /// <summary>Acts on an entity with a <see cref="HomeRiskClass.High"/> action.</summary>
    public const string ActHigh = "home.act_high";
}

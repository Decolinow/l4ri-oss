namespace Lari.AI.Core.Status.Domain;

/// <summary>The colour of a figure, decided on the server from the thresholds; the frontend only maps it to a tone.</summary>
public enum StatusSeverity
{
    /// <summary>Healthy.</summary>
    Ok,
    /// <summary>Needs attention soon.</summary>
    Amber,
    /// <summary>Needs attention now.</summary>
    Red,
    /// <summary>Could not be determined.</summary>
    Unknown
}

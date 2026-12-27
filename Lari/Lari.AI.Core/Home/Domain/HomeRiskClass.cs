namespace Lari.AI.Core.Home.Domain;

/// <summary>How dangerous reading or acting on something in the home is. The values are ordered: a greater value is more dangerous.</summary>
public enum HomeRiskClass
{
    /// <summary>Only reads a state.</summary>
    Read = 0,
    /// <summary>Done at once: lights, switches marked low, fans, media players, scenes.</summary>
    Low = 1,
    /// <summary>Needs the user to confirm (spoken or typed): switches, climate, ordinary covers, vacuums, locking a lock.</summary>
    Medium = 2,
    /// <summary>Needs an approval in the console and is never approved by voice: unlocking, garage and gate, alarm, camera, siren, valve, scripts and anything unknown.</summary>
    High = 3
}

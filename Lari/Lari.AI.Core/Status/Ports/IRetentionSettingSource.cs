namespace Lari.AI.Core.Status.Ports;

/// <summary>A retention setting a module enforces, shown in the retention section of the system status.</summary>
/// <param name="Key">Stable identifier of the row.</param>
/// <param name="Label">What is kept, in plain English.</param>
/// <param name="Retention">How long it is kept.</param>
/// <param name="Source">The setting or rule that decides it.</param>
public sealed record RetentionSetting(string Key, string Label, TimeSpan Retention, string Source);

/// <summary>Registered by a module that deletes data after a time, so the status shows it only when the module is present.</summary>
public interface IRetentionSettingSource
{
    /// <summary>The settings in force.</summary>
    IEnumerable<RetentionSetting> RetentionSettings { get; }
}

namespace Lari.AI.Core.Status.Domain;

/// <summary>The limits that turn a figure amber or red. The defaults are the ones the host uses when nothing is configured.</summary>
public sealed record StatusThresholds(
    int LatencyAmberMs = 500,
    int VolumeFreeAmberPercent = 15,
    int VolumeFreeRedPercent = 5,
    int RedisMemoryAmberPercent = 80,
    int BackupAmberHours = 24,
    int BackupRedHours = 168);

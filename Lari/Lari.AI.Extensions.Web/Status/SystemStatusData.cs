namespace Lari.AI.Extensions.Web.Status;

/// <summary>Work that waits for a human: tool calls of paused runs, and background actions by status. Tenant level.</summary>
public sealed record SystemStatusApprovals(int PendingApprovals, int BackgroundPending, int BackgroundApproved, int BackgroundRunning);

/// <summary>The last run of one scheduled trigger in the tenant. <c>LastDurationSeconds</c> is null while it runs.</summary>
public sealed record SystemStatusScheduledTrigger(string Name, DateTimeOffset LastStartedAt, double? LastDurationSeconds, string Outcome, string? Error);

/// <summary>One retention setting in force. <c>Seconds</c> is null for a setting that is off; <c>Source</c> names the configuration key.</summary>
public sealed record SystemStatusRetentionRow(string Key, string Label, long? Seconds, string Source);

/// <summary>The run, tool and rate limits in force. A duration of 0 seconds means no limit.</summary>
public sealed record SystemStatusLimits(
    bool RateLimitingEnabled,
    int RunsPermitPerMinute,
    int AuthPermitPerMinute,
    int MaxIterations,
    int MaxToolCalls,
    int MaxDelegationDepth,
    int MaxParallelToolCalls,
    long MaxExecutionDurationSeconds,
    long MaxIndividualToolDurationSeconds,
    long ModelStreamIdleTimeoutSeconds);

/// <summary>The thresholds of the entity extraction in force (<c>Rag:EntityExtraction:*</c>).</summary>
public sealed record SystemStatusExtraction(int BatchSize, int MaxEntitiesPerChunk, int MinChunkCharacters, int MinMentions);

/// <summary>The last backup this install can see. Not monitored when no backup directory is mounted.</summary>
public sealed record SystemStatusBackup(bool Monitored, DateTimeOffset? LastBackupAt, double? AgeHours, int FileCount, string Severity);
